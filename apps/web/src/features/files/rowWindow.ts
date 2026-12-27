import { type RefObject, useCallback, useLayoutEffect, useRef, useState } from 'react';

/** Shorter lists are rendered completely (the browser's own search and everything else just works). */
export const WINDOW_MIN_ITEMS = 200;
/** Rows rendered above and below the visible ones. */
const OVERSCAN = 12;
/** The window moves in steps of this many rows, so scrolling does not render on every event. */
const STEP = 6;

/** A run of items `[from, to)`, or the height of the rows left out before it. */
export type RowPart = { from: number; to: number } | { gap: number };

interface Layout { first: number; last: number; stride: number; rowGap: number; columns: number }
/** Until the real sizes are known: a screenful of list rows. */
const INITIAL: Layout = { first: 0, last: 40, stride: 44, rowGap: 0, columns: 1 };

/** Rows `first..last` plus the rows of the `keep` items, with the heights between them. */
export function rowParts(count: number, { first, last, stride, rowGap, columns }: Layout, keep: number[]): RowPart[] {
  const rows = Math.ceil(count / columns);
  const start = Math.max(0, Math.min(first, rows - 1));
  const end = Math.min(rows, Math.max(last, start + 1));
  const wanted = keep.filter((i) => i >= 0 && i < count).map((i) => Math.floor(i / columns)).filter((r) => r < start || r >= end);
  const runs = [[start, end], ...[...new Set(wanted)].map((r) => [r, r + 1])].sort((a, b) => a[0] - b[0]);
  const parts: RowPart[] = [];
  let done = 0;
  for (const [a, b] of [...runs, [rows, rows]]) {
    if (a > done) parts.push({ gap: (a - done) * stride - rowGap });
    if (b > a) parts.push({ from: a * columns, to: Math.min(count, b * columns) });
    done = Math.max(done, b);
  }
  return parts;
}

function scrollParent(el: HTMLElement): HTMLElement | null {
  for (let p = el.parentElement; p; p = p.parentElement) if (/auto|scroll/.test(getComputedStyle(p).overflowY)) return p;
  return null;
}

/**
 * Which items of a long list (`<tbody>`) or CSS grid to render: the rows near the visible part of
 * its scroll container. All rows must have the same height and items carry `data-item-id`. The rows
 * of `keep` always stay: the focused item (keyboard, focus after dialogs) and one being dragged.
 */
export function useRowWindow<T extends HTMLElement>(count: number, keep: number[]): { ref: RefObject<T | null>; parts: RowPart[] } {
  const ref = useRef<T>(null);
  const [layout, setLayout] = useState(INITIAL);
  const windowed = count >= WINDOW_MIN_ITEMS;

  const measure = useCallback(() => {
    const el = ref.current;
    const item = el?.querySelector<HTMLElement>('[data-item-id]');
    if (!el || !item) return;
    const style = getComputedStyle(el);
    const grid = style.display === 'grid';
    const rowGap = grid ? parseFloat(style.rowGap) || 0 : 0;
    const columns = grid ? Math.max(1, style.gridTemplateColumns.split(' ').length) : 1;
    const stride = (item.getBoundingClientRect().height || INITIAL.stride) + rowGap;
    const scroller = scrollParent(el);
    const view = scroller ? scroller.getBoundingClientRect() : { top: 0, height: window.innerHeight };
    const above = view.top - el.getBoundingClientRect().top - (parseFloat(style.paddingTop) || 0);
    const first = Math.max(0, Math.floor((above / stride - OVERSCAN) / STEP) * STEP);
    const last = Math.max(1, Math.ceil(((above + view.height) / stride + OVERSCAN) / STEP) * STEP);
    setLayout((l) => (l.first === first && l.last === last && l.stride === stride && l.rowGap === rowGap && l.columns === columns
      ? l : { first, last, stride, rowGap, columns }));
  }, []);

  useLayoutEffect(() => {
    const el = ref.current;
    if (!windowed || !el) return;
    measure();
    const target = scrollParent(el) ?? window;
    target.addEventListener('scroll', measure, { passive: true });
    const sizes = new ResizeObserver(measure);
    sizes.observe(el);
    if (target instanceof HTMLElement) sizes.observe(target);
    return () => { target.removeEventListener('scroll', measure); sizes.disconnect(); };
  }, [windowed, measure]);

  return { ref, parts: windowed ? rowParts(count, layout, keep) : [{ from: 0, to: count }] };
}
