import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { setAccessToken } from '@/lib/api';
import { AUTH, json, routeFetch } from '@/test/fetch';
import { eventParser, LiveChanges, MAX_RETRY_MS, retryDelay, SILENCE_MS } from './event-stream';

const enc = new TextEncoder();
const hello = (cursors: Record<string, string>) => `event: hello\ndata: ${JSON.stringify({ cursor: cursors.personal, cursors })}\n\n`;

/** A server whose event streams the test writes to. */
function server() {
  const streams: { send(text: string): void; end(): void; auth: string | undefined }[] = [];
  const answer: { next: (() => Response) | null } = { next: null };
  const routes = routeFetch({
    'POST /api/auth/refresh': json(200, { ...AUTH, accessToken: 'new' }),
    'GET /api/sync/v1/events': (call) => {
      if (answer.next) { const r = answer.next(); answer.next = null; return r; }
      let ctrl!: ReadableStreamDefaultController<Uint8Array>;
      const body = new ReadableStream<Uint8Array>({ start(c) { ctrl = c; } });
      streams.push({ send: (s) => ctrl.enqueue(enc.encode(s)), end: () => ctrl.close(), auth: call.headers.Authorization });
      return new Response(body, { headers: { 'content-type': 'text/event-stream; charset=utf-8' } });
    },
  });
  return { streams, answer, opened: () => routes.count('GET /api/sync/v1/events') };
}
const flush = () => vi.advanceTimersByTimeAsync(0);

let live: LiveChanges;
const onAccount = vi.fn();
beforeEach(() => { vi.useFakeTimers(); setAccessToken('tok'); onAccount.mockClear(); live = new LiveChanges(onAccount); });
afterEach(() => { live.stop(); vi.useRealTimers(); vi.restoreAllMocks(); setAccessToken(null); });

it('parses events split anywhere, and skips pings', () => {
  const got: string[][] = [];
  const feed = eventParser((n, d) => got.push([n, d]));
  for (const part of ['event: cha', 'nges\nda', 'ta: {"a":1}\r\n', '\n: ping\n\nevent: account\ndata: {}\n', '\n']) feed(part);
  expect(got).toEqual([['changes', '{"a":1}'], ['account', '{}']]);
});

it('knows the head of every space while connected, and nothing afterwards', async () => {
  const s = server();
  const changed = vi.fn();
  live.subscribe(changed);
  live.start();
  await flush();
  expect(s.streams[0].auth).toBe('Bearer tok');
  expect(live.head('personal')).toBeNull(); // not before the server said hello
  s.streams[0].send(hello({ personal: '5', team: '9' }));
  await flush();
  expect([live.head('personal'), live.head('team'), live.head('other')]).toEqual(['5', '9', null]);
  s.streams[0].send('event: changes\ndata: {"space":"team","cursor":"10"}\n\nevent: account\ndata: {}\n\n');
  await flush();
  expect(live.head('team')).toBe('10');
  expect(onAccount).toHaveBeenCalledTimes(1);
  changed.mockClear();
  s.streams[0].end();
  await flush();
  expect(live.head('team')).toBeNull();
  expect(changed).toHaveBeenCalled();
  await vi.advanceTimersByTimeAsync(2_000);
  expect(s.opened()).toBe(2);
});

it('reconnects when nothing, not even a ping, arrives any more', async () => {
  const s = server();
  live.start();
  await flush();
  s.streams[0].send(hello({ personal: '5' }));
  await vi.advanceTimersByTimeAsync(SILENCE_MS - 1_000);
  s.streams[0].send(': ping\n\n');
  await vi.advanceTimersByTimeAsync(SILENCE_MS - 1_000);
  expect(live.head('personal')).toBe('5');
  await vi.advanceTimersByTimeAsync(3_000);
  expect(s.opened()).toBe(2);
});

it('renews an expired access token', async () => {
  const s = server();
  s.answer.next = () => json(401, { code: 'unauthorized', message: 'x' });
  live.start();
  await flush();
  expect(s.streams[0].auth).toBe('Bearer new');
});

it.each([
  ['a server without events', () => json(404, { code: 'not_found', message: 'x' })],
  ['a proxy that answers with a page', () => new Response('<html>', { headers: { 'content-type': 'text/html' } })],
  ['too many streams', () => new Response('event: bye\ndata: {"reason":"too_many_streams"}\n\n', { headers: { 'content-type': 'text/event-stream' } })],
])('does not hurry back to %s', async (_name, answer) => {
  const s = server();
  s.answer.next = answer;
  live.start();
  await vi.advanceTimersByTimeAsync(MAX_RETRY_MS - 1_000);
  expect(s.opened()).toBe(1);
  await vi.advanceTimersByTimeAsync(1_000);
  expect(s.opened()).toBe(2);
});

it('waits longer after every failure, up to a minute', () => {
  expect([0, 1, 3, 10].map((n) => retryDelay(n, 1))).toEqual([1_000, 2_000, 8_000, 60_000]);
  expect(retryDelay(3, 0)).toBe(4_000);
});

it('stops for good, also while waiting to reconnect', async () => {
  const s = server();
  live.start();
  await flush();
  s.streams[0].send(hello({ personal: '5' }));
  await flush();
  live.stop();
  expect(live.head('personal')).toBeNull();
  await vi.advanceTimersByTimeAsync(5 * MAX_RETRY_MS);
  expect(s.opened()).toBe(1);
});

it('closes a stream with an event it cannot read, and opens a new one', async () => {
  const s = server();
  live.start();
  await flush();
  const { signal } = vi.mocked(fetch).mock.calls.at(-1)![1]!;
  s.streams[0].send('event: hello\ndata: {"cursors"\n\n');
  await flush();
  expect(signal!.aborted).toBe(true);
  await vi.advanceTimersByTimeAsync(2_000);
  expect(s.opened()).toBe(2);
});
