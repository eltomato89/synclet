import type { SearchHit, SearchResponse } from '@synclet/shared';
import { expect, it } from 'vitest';
import { mergePages, nextOffset, searchUrl } from './queries';

it('searches everywhere, in a folder subtree, or in a whole space', () => {
  expect(searchUrl('a b', null)).toBe('/sync/v1/search?q=a+b&limit=30');
  expect(searchUrl('x', 'd_1')).toBe('/sync/v1/search?q=x&limit=30&folder=d_1');
  // A space root scopes by space (the server's `space=` filter).
  expect(searchUrl('x', 'r_6f1c2b1e-1111-4a2b-8c3d-000000000001')).toBe('/sync/v1/search?q=x&limit=30&space=6f1c2b1e-1111-4a2b-8c3d-000000000001');
});

const page = (ids: string[], total: number): SearchResponse => ({ hits: ids.map((id) => ({ item: { id } }) as SearchHit), total });
const ids = (from: number, n: number) => Array.from({ length: n }, (_, i) => `f_${from + i}`);

it('pages with the server offset until every match is loaded', () => {
  expect(searchUrl('x', null, 30)).toBe('/sync/v1/search?q=x&limit=30&offset=30');
  expect(nextOffset([page(ids(0, 30), 45)])).toBe(30);
  // A hit deleted while the server answered is missing from the page but still counted by its offset.
  expect(nextOffset([page(ids(0, 29), 45)])).toBe(30);
  expect(nextOffset([page(ids(0, 30), 45), page(ids(30, 15), 45)])).toBeUndefined();
  expect(nextOffset([page(ids(0, 30), 30)])).toBeUndefined();
  expect(nextOffset([page([], 45)])).toBeUndefined();
  // The server clamps the offset to 10000: asking for more would repeat that page for ever.
  const full = (n: number) => Array.from({ length: n }, () => page(ids(0, 30), 50_000));
  expect(nextOffset(full(333))).toBe(9_990);
  expect(nextOffset(full(334))).toBeUndefined();
});

it('lists a match once when it shows up on two pages, with the latest total', () => {
  const merged = mergePages([page(['a', 'b'], 4), page(['b', 'c'], 3)]);
  expect(merged.hits.map((h) => h.item.id)).toEqual(['a', 'b', 'c']);
  expect(merged.total).toBe(3);
});
