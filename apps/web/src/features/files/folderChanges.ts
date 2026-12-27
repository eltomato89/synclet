import type { SyncChange, SyncChangesPage, SyncItem } from '@synclet/shared';
import { useQueryClient } from '@tanstack/react-query';
import { useEffect, useMemo, useRef } from 'react';
import { useLiveChanges } from '@/features/live/LiveProvider';
import { spaceOfItem } from '@/features/spaces/useSpaces';
import { api } from '@/lib/api';

/** A loaded folder; `cursor` is the state of its space the listing is at least as new as. */
export interface FolderData { folder: SyncItem; items: SyncItem[]; cursor: string }

/** Pause between two looks at the journal while changes elsewhere in the space keep coming. */
const LOOK_GAP_MS = 1_000;
/** Pause between two reloads of a folder while changes keep coming (at least as long as a reload takes). */
export const RELOAD_GAP_MS = 2_000;
/**
 * A finished thumbnail is not announced (SYNC_API.md §9.1): look for missing ones this long after a
 * listing, then give up until something changes (a broken picture never gets one).
 */
export const THUMBNAIL_RETRY_MS = [5_000, 15_000, 45_000];

const same = (a: SyncItem | undefined, b: SyncItem) => !!a && a.etag === b.etag && a.name === b.name && a.parentId === b.parentId;

/** Whether a journal page says something the listing does not show yet. */
export function affectsFolder(changes: SyncChange[], { folder, items }: Pick<FolderData, 'folder' | 'items'>): boolean {
  const byId = new Map(items.map((i) => [i.id, i]));
  return changes.some((c) => {
    if (c.op === 'delete') return c.id === folder.id || byId.has(c.id);
    const { item } = c;
    if (item.id === folder.id) return !same(folder, item);
    if (item.parentId === folder.id || byId.has(item.id)) return !same(byId.get(item.id), item);
    // A file in a sub-folder can change that folder's thumbnail.
    return item.type === 'file' && !!item.parentId && byId.has(item.parentId);
  });
}

const THUMBNAIL_KINDS = new Set(['image', 'video', 'pdf']);
const lacksThumbnail = (i: SyncItem) => i.type === 'file' && !i.preview?.thumbnail && THUMBNAIL_KINDS.has(i.preview?.kind ?? '');

/** Reloads an open folder when the change journal of its space says that it changed. */
export function useFolderChanges(folderId: string, data: FolderData | undefined, updatedAt: number): void {
  const qc = useQueryClient();
  const live = useLiveChanges();
  const space = data && spaceOfItem(data.folder);
  const cursor = data?.cursor;
  /** End and duration of the last reload, across listings. */
  const last = useRef({ end: 0, took: 0 });
  /** Looks for missing thumbnails so far; `inside`: a file in a sub-folder lacks one, so that folder's picture will change. */
  const looks = useRef({ missing: 0, n: 0, inside: false });

  useEffect(() => {
    if (!space || cursor === undefined) return;
    let stopped = false;
    let running = false;
    let wait: number | undefined;
    const pause = (ms: number) => new Promise<void>((resolve) => { wait = window.setTimeout(resolve, ms); });
    /** Everything up to `from` is known not to matter; `seen` is the head that was looked at last. */
    let from = cursor;
    let seen: string | null = cursor;

    /** False when the folder has to be reloaded. */
    const unaffected = async () => {
      for (;;) {
        const page = await api<SyncChangesPage>(`/sync/v1/changes?${new URLSearchParams({ space, cursor: from, limit: '1000' })}`);
        const now = qc.getQueryData<FolderData>(['folder', folderId]);
        if (!now || affectsFolder(page.changes, now)) {
          looks.current = { ...looks.current, n: 0, inside: page.changes.some((c) => c.op === 'upsert' && c.item.parentId !== folderId && lacksThumbnail(c.item)) };
          return false;
        }
        from = page.cursor;
        if (!page.hasMore) return true;
      }
    };
    const check = async () => {
      if (running) return;
      running = true;
      for (let head = live.head(space); !stopped && head !== null && head !== seen; head = live.head(space)) {
        // Also after an error (e.g. an expired cursor): then only a new listing helps.
        const ok = await unaffected().catch(() => false);
        if (stopped) break;
        seen = head;
        if (ok) { await pause(LOOK_GAP_MS); continue; }
        await pause(Math.max(0, last.current.end + Math.max(RELOAD_GAP_MS, last.current.took) - Date.now()));
        if (stopped) break;
        const start = Date.now();
        // Joins a reload that is running already; one that began too early ends with an older cursor and is checked again.
        await qc.invalidateQueries({ queryKey: ['folder', folderId] }, { cancelRefetch: false });
        last.current = { end: Date.now(), took: Date.now() - start };
      }
      running = false;
    };
    const off = live.subscribe(() => void check());
    void check();
    return () => { stopped = true; window.clearTimeout(wait); off(); };
  }, [qc, live, folderId, space, cursor]);

  // ---- thumbnails that are not there yet --------------------------------------------------------
  const items = data?.items;
  const missing = useMemo(() => items?.filter(lacksThumbnail).length ?? 0, [items]);
  useEffect(() => {
    if (looks.current.missing !== missing) looks.current = { ...looks.current, missing, n: 0 };
    const delay = THUMBNAIL_RETRY_MS[looks.current.n];
    if ((!missing && !looks.current.inside) || delay === undefined) return;
    const timer = window.setTimeout(() => {
      looks.current.n++;
      void qc.invalidateQueries({ queryKey: ['folder', folderId] }, { cancelRefetch: false });
    }, delay);
    return () => window.clearTimeout(timer);
  }, [qc, folderId, missing, updatedAt]);
}
