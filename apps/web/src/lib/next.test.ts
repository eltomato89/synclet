import { expect, it } from 'vitest';
import { safeNext } from './next';

it('accepts same-origin paths only', () => {
  expect(safeNext('/files/d_1?x=1')).toBe('/files/d_1?x=1');
  expect(safeNext(null)).toBe('/files');
  expect(safeNext('https://evil.example')).toBe('/files');
  expect(safeNext('//evil.example')).toBe('/files');
  expect(safeNext('/\\evil.example')).toBe('/files');
  expect(safeNext('/login?next=/x')).toBe('/files');
});

it('rejects what a browser would turn into another origin or back into the login page', () => {
  for (const bad of ['/\t/evil.example', '/\n//evil', '/\r/evil', '\t//evil', '/files\\..\\x', '/.//evil.example', '/x/..//evil.example', '/./login', '/%2e/setup']) {
    expect(safeNext(bad), JSON.stringify(bad)).toBe('/files');
  }
  expect(safeNext('/search?q=ä b#x')).toBe('/search?q=%C3%A4%20b#x');
});
