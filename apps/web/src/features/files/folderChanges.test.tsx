import type { SyncChange, SyncItem } from '@synclet/shared';
import { act, cleanup, renderHook } from '@testing-library/react';
import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { LiveContext } from '@/features/live/LiveProvider';
import type { LiveChanges } from '@/features/live/event-stream';
import { json, routeFetch } from '@/test/fetch';
import { testQueryClient } from '@/test/query';
import { syncItem } from '@/test/spaces';
import { affectsFolder, RELOAD_GAP_MS, THUMBNAIL_RETRY_MS } from './folderChanges';
import { FALLBACK_POLL_MS, useFolder } from './queries';

const folder = syncItem({ id: 'd_1', name: 'Photos', type: 'folder', kind: 'folder' });
const child = (id: string, p: Partial<SyncItem> = {}) => syncItem({ id, name: `${id}.txt`, parentId: 'd_1', ...p });
const sub = child('d_2', { type: 'folder', kind: 'folder', name: 'Sub' });
const upsert = (item: SyncItem): SyncChange => ({ op: 'upsert', item });

describe('affectsFolder', () => {
  const data = { folder, items: [child('f_1'), sub] };
  it.each<[string, SyncChange, boolean]>([
    ['a new child', upsert(child('f_9')), true],
    ['a changed child', upsert(child('f_1', { etag: 'e2' })), true],
    ['a renamed child', upsert(child('f_1', { name: 'x' })), true],
    ['a child moved away', upsert(child('f_1', { parentId: 'd_7' })), true],
    ['a deleted child', { op: 'delete', id: 'f_1' }, true],
    ['the folder renamed', upsert({ ...folder, name: 'Pictures' }), true],
    ['the folder deleted', { op: 'delete', id: 'd_1' }, true],
    ['a file in a sub-folder (its thumbnail)', upsert(child('f_8', { parentId: 'd_2' })), true],
    ['a child as it is listed already (the own upload)', upsert(child('f_1')), false],
    ['something elsewhere', upsert(child('f_8', { parentId: 'd_7' })), false],
    ['an unknown id deleted', { op: 'delete', id: 'f_8' }, false],
  ])('%s: %s', (_name, change, expected) => { expect(affectsFolder([change], data)).toBe(expected); });
});

describe('useFolder', () => {
  let head: string | null;
  let items: SyncItem[];
  let cursor: string;
  let changes: SyncChange[];
  const subs = new Set<() => void>();
  const live = { head: () => head, subscribe: (f: () => void) => { subs.add(f); return () => subs.delete(f); } } as unknown as LiveChanges;
  const announce = async (c: string | null) => { head = c; await act(async () => { subs.forEach((f) => f()); await vi.advanceTimersByTimeAsync(0); }); };
  const pass = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms));

  beforeEach(() => { vi.useFakeTimers(); head = '1'; items = [child('f_1')]; cursor = '1'; changes = []; });
  afterEach(() => { cleanup(); vi.useRealTimers(); vi.restoreAllMocks(); subs.clear(); });

  async function open() {
    const { count, calls } = routeFetch({
      'GET /api/sync/v1/items/d_1': json(200, folder),
      'GET /api/sync/v1/items/d_1/children': () => json(200, { items, nextPageToken: null, cursor }),
      'GET /api/sync/v1/changes': () => json(200, { changes, cursor: head, hasMore: false }),
    });
    const { wrapper: Q } = testQueryClient();
    const wrapper = ({ children }: { children: ReactNode }) => <Q><LiveContext value={live}>{children}</LiveContext></Q>;
    const hook = renderHook(() => { const q = useFolder('d_1'); return { data: q.data, error: q.error }; }, { wrapper });
    await pass(0);
    expect(hook.result.current.data?.items).toHaveLength(items.length);
    return {
      ...hook, calls,
      listings: () => count('GET /api/sync/v1/items/d_1/children'),
      looks: () => count('GET /api/sync/v1/changes'),
    };
  }

  it('is not loaded again while nothing changes', async () => {
    const f = await open();
    await pass(10 * 60_000);
    expect(f.listings()).toBe(1);
    expect(f.looks()).toBe(0);
  });

  it('looks at what changed, and is loaded again only when that concerns the folder', async () => {
    const f = await open();
    changes = [upsert(child('f_8', { parentId: 'd_7' }))];
    await announce('2');
    await pass(RELOAD_GAP_MS);
    expect(f.calls.at(-1)?.path).toBe('/api/sync/v1/changes?space=personal&cursor=1&limit=1000');
    expect([f.looks(), f.listings()]).toEqual([1, 1]);

    changes = [upsert(child('f_2'))];
    items = [child('f_1'), child('f_2')];
    cursor = '3';
    await announce('3');
    await pass(RELOAD_GAP_MS);
    // The look before got as far as cursor 2.
    expect(f.calls.filter((c) => c.path.includes('/changes')).at(-1)?.path).toContain('cursor=2');
    expect(f.result.current.data?.items).toHaveLength(2);
    expect([f.looks(), f.listings()]).toEqual([2, 2]);
    await pass(60_000);
    expect([f.looks(), f.listings()]).toEqual([2, 2]);
  });

  it('pauses between reloads while changes keep coming', async () => {
    const f = await open();
    for (let i = 2; i <= 41; i++) { // four a second, for ten seconds
      changes = [upsert(child(`f_new${i}`))];
      cursor = String(i);
      await announce(cursor);
      await pass(250);
    }
    expect(f.listings()).toBeGreaterThan(3);
    expect(f.listings()).toBeLessThanOrEqual(1 + 10_000 / RELOAD_GAP_MS + 1);
  });

  it('does not repeat a reload that fails until the next change', async () => {
    const f = await open();
    changes = [{ op: 'delete', id: 'd_1' }];
    vi.mocked(fetch).mockImplementation(async (url) => (String(url).includes('/changes')
      ? json(200, { changes, cursor: head, hasMore: false }) : json(404, { code: 'not_found', message: 'x' })));
    await announce('2');
    await pass(1_000);
    expect(f.result.current.error).toMatchObject({ status: 404 });
    const before = vi.mocked(fetch).mock.calls.length;
    await pass(10_000);
    expect(vi.mocked(fetch).mock.calls.length).toBe(before);
  });

  it('is polled slowly while the stream is down, and catches up when it is back', async () => {
    const f = await open();
    await announce(null);
    await pass(FALLBACK_POLL_MS);
    expect(f.listings()).toBe(2);
    changes = [upsert(child('f_2'))];
    cursor = '7';
    await announce('7');
    await pass(RELOAD_GAP_MS);
    expect(f.listings()).toBe(3);
  });

  it('looks a few times for thumbnails that are not finished yet', async () => {
    items = [child('f_1', { preview: { kind: 'image', thumbnail: false } })];
    const f = await open();
    await pass(THUMBNAIL_RETRY_MS[0]);
    expect(f.listings()).toBe(2);
    await pass(10 * 60_000);
    expect(f.listings()).toBe(1 + THUMBNAIL_RETRY_MS.length);
  });
});
