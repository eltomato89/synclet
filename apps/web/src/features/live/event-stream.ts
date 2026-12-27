import { ApiError, apiFetch } from '@/lib/api';

/**
 * The server's change notifications (`GET /sync/v1/events`, SYNC_API.md §5a): which space changed,
 * never what. `EventSource` cannot send the access token, so the stream is read with fetch.
 */

/** Nothing received for this long (the server pings every 25 s): the connection is dead. */
export const SILENCE_MS = 60_000;
export const MAX_RETRY_MS = 60_000;
/** A stream open for this long was a good one: the next attempt starts with a short wait again. */
const STABLE_MS = 30_000;

/** Incremental parser for `text/event-stream`; comment lines (pings) are skipped. */
export function eventParser(onEvent: (name: string, data: string) => void): (chunk: string) => void {
  let buffer = '';
  let name = '';
  let data: string[] = [];
  return (chunk) => {
    buffer += chunk;
    const lines = buffer.split(/\r?\n/);
    buffer = lines.pop()!;
    for (const line of lines) {
      if (line === '') {
        if (data.length) onEvent(name || 'message', data.join('\n'));
        name = '';
        data = [];
      } else if (line.startsWith('event:')) name = line.slice(6).trim();
      else if (line.startsWith('data:')) data.push(line.slice(5).replace(/^ /, ''));
    }
  };
}

/** Wait before the next attempt: 1 s doubling up to a minute, with jitter. */
export const retryDelay = (failures: number, random = Math.random()) =>
  Math.min(MAX_RETRY_MS, 1000 * 2 ** failures) * (0.5 + random / 2);

/** Client of one event stream; reconnects on its own until `stop()`. */
export class LiveChanges {
  /** Newest known cursor per space (API id); only meaningful while connected. */
  private heads = new Map<string, string>();
  private connected = false;
  private readonly listeners = new Set<() => void>();
  private running: AbortController | null = null;

  /** `onAccount`: the user's spaces or rights changed. */
  constructor(private readonly onAccount: () => void = () => {}) {}

  /** The space's newest cursor, or null when its changes are not announced here (then poll). */
  head = (space: string): string | null => (this.connected ? this.heads.get(space) ?? null : null);

  /** Called when a head changed, and when the stream connected or broke. */
  subscribe = (fn: () => void): (() => void) => {
    this.listeners.add(fn);
    return () => { this.listeners.delete(fn); };
  };

  start(): void {
    if (this.running) return;
    this.running = new AbortController();
    void this.run(this.running.signal);
  }

  stop(): void {
    this.running?.abort();
    this.running = null;
    this.disconnected();
  }

  private emit() { for (const l of [...this.listeners]) l(); }

  private disconnected() {
    if (!this.connected) return;
    this.connected = false;
    this.heads.clear();
    this.emit();
  }

  private async run(stopped: AbortSignal): Promise<void> {
    let failures = 0;
    while (!stopped.aborted) {
      const openedAt = Date.now();
      let backOff = false;
      try {
        backOff = await this.read(stopped);
      } catch (e) {
        // No such route, too many streams or requests, a session that is over, a proxy's own page: no use hurrying.
        backOff = e instanceof ApiError && e.status >= 200 && e.status < 500;
      }
      if (stopped.aborted) return;
      this.disconnected();
      failures = Date.now() - openedAt >= STABLE_MS ? 0 : failures + 1;
      await sleep(backOff ? MAX_RETRY_MS : retryDelay(failures), stopped);
    }
  }

  /** Reads one stream to its end. Resolves true when the server asked for a longer pause. */
  private async read(stopped: AbortSignal): Promise<boolean> {
    const connection = new AbortController();
    const abort = () => connection.abort();
    stopped.addEventListener('abort', abort);
    let silence = window.setTimeout(abort, SILENCE_MS);
    let crowded = false;
    try {
      const res = await apiFetch('/sync/v1/events', { headers: { Accept: 'text/event-stream' }, cache: 'no-store', signal: connection.signal });
      if (!res.body || !res.headers.get('content-type')?.startsWith('text/event-stream')) {
        abort();
        throw new ApiError(res.status, 'unknown', 'not an event stream');
      }
      const feed = eventParser((name, data) => {
        if (stopped.aborted) return;
        if (name === 'bye') crowded = (JSON.parse(data) as { reason?: string }).reason === 'too_many_streams';
        else this.onEvent(name, data);
      });
      const reader = res.body.getReader();
      connection.signal.addEventListener('abort', () => void reader.cancel().catch(() => {}));
      const decoder = new TextDecoder();
      for (;;) {
        const { done, value } = await reader.read();
        if (done) return crowded;
        window.clearTimeout(silence);
        silence = window.setTimeout(abort, SILENCE_MS);
        feed(decoder.decode(value, { stream: true }));
      }
    } finally {
      abort(); // also after an event that cannot be read: otherwise the stream would stay open next to the new one
      window.clearTimeout(silence);
      stopped.removeEventListener('abort', abort);
    }
  }

  private onEvent(name: string, data: string) {
    if (name === 'hello') {
      this.heads = new Map(Object.entries((JSON.parse(data) as { cursors?: Record<string, string> }).cursors ?? {}));
      this.connected = true;
      this.emit();
    } else if (name === 'changes') {
      const { space, cursor } = JSON.parse(data) as { space: string; cursor: string };
      this.heads.set(space, cursor);
      this.emit();
    } else if (name === 'account') this.onAccount();
  }
}

function sleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    const done = () => { window.clearTimeout(timer); signal.removeEventListener('abort', done); resolve(); };
    const timer = window.setTimeout(done, ms);
    signal.addEventListener('abort', done);
  });
}
