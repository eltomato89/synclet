import type { SearchHit, SearchResponse } from '@synclet/shared';
import { keepPreviousData, useInfiniteQuery } from '@tanstack/react-query';
import { useEffect, useState } from 'react';
import { PERSONAL, spaceIdOfRoot } from '@/features/spaces/useSpaces';
import { api } from '@/lib/api';

export const SEARCH_DEBOUNCE_MS = 200;
/** Server limit for `q` (MAX_QUERY_CHARS). */
export const MAX_QUERY_LENGTH = 200;
const PAGE = 30;
/** The server clamps larger offsets to this value, which would repeat the same page. */
const MAX_OFFSET = 10_000;

/** `value`, updated only after it stopped changing for `ms`. */
export function useDebounced<T>(value: T, ms: number): T {
  const [v, setV] = useState(value);
  useEffect(() => {
    const id = window.setTimeout(() => setV(value), ms);
    return () => window.clearTimeout(id);
  }, [value, ms]);
  return v;
}

/** `folderId` limits the search to that subtree; a space root (`r_<uuid>`) to that whole space. */
export function searchUrl(q: string, folderId: string | null, offset = 0): string {
  const qs = new URLSearchParams({ q, limit: String(PAGE) });
  if (offset > 0) qs.set('offset', String(offset));
  const space = folderId ? spaceIdOfRoot(folderId) : null;
  if (space && space !== PERSONAL) qs.set('space', space);
  else if (folderId) qs.set('folder', folderId);
  return `/sync/v1/search?${qs.toString()}`;
}

/** Offset of the page after `pages`; undefined when every match is loaded (or the server pages no further). */
export function nextOffset(pages: SearchResponse[]): number | undefined {
  const last = pages.at(-1);
  // Count whole pages, not hits: the server drops a match deleted while it answered, but still counts it in the offset.
  const offset = pages.length * PAGE;
  return last && last.hits.length > 0 && offset < last.total && offset <= MAX_OFFSET ? offset : undefined;
}

/** All pages as one response. A match that moved to a later page between two requests is listed once. */
export function mergePages(pages: SearchResponse[]): SearchResponse {
  const byId = new Map<string, SearchHit>();
  for (const h of pages.flatMap((p) => p.hits)) if (!byId.has(h.item.id)) byId.set(h.item.id, h);
  return { hits: [...byId.values()], total: pages.at(-1)?.total ?? 0 };
}

/** Debounced, paged search; disabled for an empty query. `folderId` limits it to that subtree. */
export function useSearch(query: string, folderId: string | null) {
  const q = useDebounced(query.trim().slice(0, MAX_QUERY_LENGTH), SEARCH_DEBOUNCE_MS);
  const result = useInfiniteQuery({
    queryKey: ['search', q, folderId],
    queryFn: ({ pageParam, signal }) => api<SearchResponse>(searchUrl(q, folderId, pageParam), { signal }),
    initialPageParam: 0,
    getNextPageParam: (_last, pages) => nextOffset(pages),
    select: (d) => mergePages(d.pages),
    enabled: q.length > 0,
    // Keep showing the previous hits while the next query runs (no flicker while typing).
    placeholderData: keepPreviousData,
    staleTime: 15_000,
    retry: false,
  });
  const current = query.trim().slice(0, MAX_QUERY_LENGTH);
  return {
    ...result,
    /** The query the shown data belongs to (lags behind while typing). */
    settledQuery: q,
    pending: q !== current || result.isFetching,
    /** The shown hits belong to another query or scope (debounce running, or placeholder data). */
    stale: q !== current || result.isPlaceholderData,
  };
}

export interface HitGroups { names: SearchHit[]; contents: SearchHit[] }

/** "Names" holds everything whose name matched (also with content), "Contents" the rest. */
export function groupHits(hits: SearchHit[]): HitGroups {
  return {
    names: hits.filter((h) => h.matched !== 'content'),
    contents: hits.filter((h) => h.matched === 'content'),
  };
}

/** Folder chain of a hit for display: `''` is the root. */
export function pathSegments(path: string): string[] {
  return path.split('/').filter(Boolean);
}

// ---- recent searches (per user, localStorage; storage may be unavailable) -----------------------

const RECENT_MAX = 6;
const RECENT_PREFIX = 'synclet.search.recent.';
const recentKey = (userId: string) => RECENT_PREFIX + userId;

export function readRecentSearches(userId: string): string[] {
  try {
    const v: unknown = JSON.parse(localStorage.getItem(recentKey(userId)) ?? '[]');
    return Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string' && x.length > 0).slice(0, RECENT_MAX) : [];
  } catch { return []; }
}

/** Puts `q` first (case-insensitive dedupe) and returns the new list. */
export function addRecentSearch(userId: string, q: string): string[] {
  const query = q.trim().slice(0, MAX_QUERY_LENGTH);
  const prev = readRecentSearches(userId);
  if (!query) return prev;
  const next = [query, ...prev.filter((x) => x.toLowerCase() !== query.toLowerCase())].slice(0, RECENT_MAX);
  try { localStorage.setItem(recentKey(userId), JSON.stringify(next)); } catch { /* storage unavailable */ }
  return next;
}

export function clearRecentSearches(userId: string): void {
  try { localStorage.removeItem(recentKey(userId)); } catch { /* storage unavailable */ }
}

/** Forgets the recent searches of every user of this browser (a session ended). */
export function clearAllRecentSearches(): void {
  try {
    for (const k of Object.keys(localStorage)) if (k.startsWith(RECENT_PREFIX)) localStorage.removeItem(k);
  } catch { /* storage unavailable */ }
}
