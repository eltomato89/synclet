import type { SyncChildrenPage, SyncItem } from '@synclet/shared';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useSyncExternalStore } from 'react';
import { useLiveChanges } from '@/features/live/LiveProvider';
import { spaceOfItem } from '@/features/spaces/useSpaces';
import { ApiError, api } from '@/lib/api';
import { type DownloadFailure, downloads } from '@/lib/download';
import { type FolderData, useFolderChanges } from './folderChanges';

export const ROOT_ID = 'root';

/**
 * Retry network/server failures, never client errors such as 404 for a missing folder, nor a
 * space whose storage is missing (503 `space_unavailable` – the page explains it right away).
 */
const retry = (count: number, err: unknown) =>
  !(err instanceof ApiError && (err.status < 500 || err.code === 'space_unavailable')) && count < 3;

/** Route for a folder: `/files` is My files, every other folder (and space root `r_<uuid>`) lives at `/files/<id>`. */
export function folderPath(folderId: string): string {
  return folderId === ROOT_ID ? '/files' : `/files/${folderId}`;
}

/** Reload of an open folder while the server does not announce its changes (no event stream). */
export const FALLBACK_POLL_MS = 60_000;
/** Next try after a folder could not be loaded. */
const ERROR_POLL_MS = 15_000;

/**
 * All children of a folder. `folderThumbnails`: folders carry their mosaic thumbnail info
 * (`preview.thumbnailKey`) – only for the folder view, where the grid shows them.
 */
export async function fetchAllChildren(folderId: string, opts: { folderThumbnails?: boolean } = {}): Promise<SyncItem[]> {
  return (await fetchListing(folderId, opts)).items;
}

/** All children, and the change cursor from before the first page: `/changes` from there misses nothing. */
async function fetchListing(folderId: string, opts: { folderThumbnails?: boolean }): Promise<{ items: SyncItem[]; cursor: string }> {
  const items: SyncItem[] = [];
  let cursor: string | undefined;
  let token: string | null = null;
  do {
    const qs: string = `limit=1000${opts.folderThumbnails ? '&folderThumbnails=1' : ''}${token ? `&pageToken=${encodeURIComponent(token)}` : ''}`;
    const page: SyncChildrenPage = await api<SyncChildrenPage>(`/sync/v1/items/${folderId}/children?${qs}`);
    items.push(...page.items);
    cursor ??= page.cursor;
    token = page.nextPageToken;
  } while (token);
  return { items, cursor: cursor! };
}

export type SortKey = 'name' | 'modifiedAt' | 'size';
export type SortDir = 'asc' | 'desc';

export function sortItems(items: SyncItem[], key: SortKey, dir: SortDir, locale: string): SyncItem[] {
  const collator = new Intl.Collator(locale, { numeric: true, sensitivity: 'base' });
  const f = dir === 'asc' ? 1 : -1;
  return [...items].sort((a, b) => {
    if (a.type !== b.type) return a.type === 'folder' ? -1 : 1;
    if (key === 'size') return f * (a.size - b.size) || collator.compare(a.name, b.name);
    if (key === 'modifiedAt') return f * a.modifiedAt.localeCompare(b.modifiedAt) || collator.compare(a.name, b.name);
    return f * collator.compare(a.name, b.name);
  });
}

/**
 * An open folder. Kept up to date by the server's change notifications (LiveProvider): it is loaded
 * again only when something in it changed. Without the event stream it is polled slowly.
 */
export function useFolder(folderId: string) {
  const live = useLiveChanges();
  const q = useQuery({
    queryKey: ['folder', folderId],
    queryFn: async (): Promise<FolderData> => {
      const [folder, listing] = await Promise.all([api<SyncItem>(`/sync/v1/items/${folderId}`), fetchListing(folderId, { folderThumbnails: true })]);
      return { folder, ...listing };
    },
    refetchInterval: ({ state }) => {
      if (state.status === 'error') return ERROR_POLL_MS;
      return state.data && live.head(spaceOfItem(state.data.folder)) !== null ? false : FALLBACK_POLL_MS;
    },
    retry,
  });
  const space = q.data && spaceOfItem(q.data.folder);
  // Renders when the stream connects or breaks: the interval above depends on it.
  useSyncExternalStore(live.subscribe, () => !!space && live.head(space) !== null);
  useFolderChanges(folderId, q.data, q.dataUpdatedAt);
  return q;
}

/** Sub-folders of a folder, for the move dialog's tree (no polling). */
export function useSubfolders(folderId: string, enabled: boolean) {
  return useQuery({
    queryKey: ['subfolders', folderId],
    queryFn: async () => (await fetchAllChildren(folderId)).filter((i) => i.type === 'folder'),
    enabled,
    staleTime: 0,
    retry,
  });
}

export function useAncestors(folderId: string) {
  const qc = useQueryClient();
  return useQuery({
    queryKey: ['ancestors', folderId],
    queryFn: async () => {
      const chain: SyncItem[] = [];
      let id: string | null = folderId;
      while (id) {
        const cur: string = id;
        const item: SyncItem = await qc.fetchQuery({ queryKey: ['item', cur], queryFn: () => api<SyncItem>(`/sync/v1/items/${cur}`), staleTime: 30_000 });
        chain.unshift(item);
        id = item.parentId;
      }
      return chain;
    },
    retry,
  });
}

/** `onError` gets a failure of the download itself; the promise rejects when there is no token for it. */
export async function downloadItem(item: SyncItem, onError: (e: DownloadFailure) => void) {
  const { url } = await api<{ url: string }>(`/sync/v1/items/${item.id}/download-token`, { method: 'POST' });
  downloads.start(url, onError);
}

export function useFileMutations() {
  const qc = useQueryClient();
  const done = (...folderIds: (string | null)[]) => {
    for (const f of folderIds) {
      if (!f) continue;
      void qc.invalidateQueries({ queryKey: ['folder', f] });
      void qc.invalidateQueries({ queryKey: ['subfolders', f] });
    }
    void qc.invalidateQueries({ queryKey: ['account'] });
    void qc.invalidateQueries({ queryKey: ['ancestors'] });
    // Deleting fills the trash and hides the item's share links; moves and renames change link names.
    void qc.invalidateQueries({ queryKey: ['trash'] });
    void qc.invalidateQueries({ queryKey: ['shares'] });
    void qc.invalidateQueries({ queryKey: ['recent'] });
    void qc.invalidateQueries({ queryKey: ['search'] });
  };
  /** A renamed or moved folder changes the breadcrumb of everything below it. */
  const forget = (item: SyncItem) => { if (item.type === 'folder') qc.removeQueries({ queryKey: ['item', item.id] }); };
  return {
    createFolder: useMutation({
      mutationFn: (v: { parentId: string; name: string }) => api<SyncItem>('/sync/v1/items', { method: 'POST', json: { parentId: v.parentId, type: 'folder', name: v.name } }),
      onSuccess: (_r, v) => done(v.parentId),
    }),
    rename: useMutation({
      mutationFn: (v: { item: SyncItem; name: string }) => api<SyncItem>(`/sync/v1/items/${v.item.id}`, { method: 'PATCH', json: { name: v.name } }),
      onSuccess: (_r, v) => { forget(v.item); done(v.item.parentId); },
    }),
    move: useMutation({
      mutationFn: (v: { item: SyncItem; targetId: string }) => api<SyncItem>(`/sync/v1/items/${v.item.id}`, { method: 'PATCH', json: { parentId: v.targetId } }),
      onSuccess: (_r, v) => { forget(v.item); done(v.item.parentId, v.targetId); },
    }),
    remove: useMutation({
      mutationFn: (item: SyncItem) => api<void>(`/sync/v1/items/${item.id}`, { method: 'DELETE' }),
      onSuccess: (_r, item) => { forget(item); done(item.parentId); },
    }),
    download: downloadItem,
  };
}
