import type { SyncItem } from '@synclet/shared';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import i18n from '@/lib/i18n';
import { testQueryClient } from '@/test/query';
import { syncItem } from '@/test/spaces';
import { FileList } from './FileList';
import { rowParts, WINDOW_MIN_ITEMS } from './rowWindow';

beforeAll(async () => {
  globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as never;
  await i18n.changeLanguage('en');
});
afterEach(() => { cleanup(); vi.restoreAllMocks(); });

describe('rowParts', () => {
  const list = { stride: 10, rowGap: 0, columns: 1 };
  /** Height of everything: must not depend on the window, or the scrollbar would jump. */
  const height = (parts: ReturnType<typeof rowParts>, l: { stride: number; rowGap: number; columns: number }) =>
    parts.reduce((h, p) => h + ('gap' in p ? p.gap + l.rowGap : Math.ceil((p.to - p.from) / l.columns) * l.stride), 0);

  it('leaves out the rows above and below', () => {
    expect(rowParts(100, { ...list, first: 20, last: 30 }, [])).toEqual([{ gap: 200 }, { from: 20, to: 30 }, { gap: 700 }]);
    expect(rowParts(100, { ...list, first: 0, last: 30 }, [0])).toEqual([{ from: 0, to: 30 }, { gap: 700 }]);
    expect(rowParts(100, { ...list, first: 90, last: 130 }, [])).toEqual([{ gap: 900 }, { from: 90, to: 100 }]);
  });

  it('keeps single rows outside of the window', () => {
    expect(rowParts(100, { ...list, first: 20, last: 30 }, [5, 99, 25, -1])).toEqual([
      { gap: 50 }, { from: 5, to: 6 }, { gap: 140 }, { from: 20, to: 30 }, { gap: 690 }, { from: 99, to: 100 },
    ]);
  });

  it('works in whole rows in a grid, and counts the space between them', () => {
    const grid = { stride: 110, rowGap: 10, columns: 4 };
    const parts = rowParts(41, { ...grid, first: 2, last: 4 }, [1, 40]);
    expect(parts).toEqual([{ from: 0, to: 4 }, { gap: 100 }, { from: 8, to: 16 }, { gap: 650 }, { from: 40, to: 41 }]);
    for (const keep of [[], [1], [30, 40]]) expect(height(rowParts(41, { ...grid, first: 2, last: 4 }, keep), grid)).toBe(11 * 110);
  });

  it('still shows something when the list became shorter than the scroll position', () => {
    expect(rowParts(5, { ...list, first: 50, last: 60 }, [])).toEqual([{ gap: 40 }, { from: 4, to: 5 }]);
  });
});

describe('a long list', () => {
  const items: SyncItem[] = Array.from({ length: 1000 }, (_, i) => syncItem({ id: `f_${i}`, name: `n${i}.txt` }));
  const actions = { open: vi.fn(), rename: vi.fn(), move: vi.fn(), remove: vi.fn(), share: vi.fn() };
  const list = (selectedId: string | null, n = items.length) => (
    <div data-testid="scroller" style={{ overflowY: 'auto' }}>
      <FileList items={items.slice(0, n)} label="Files" selectedId={selectedId} onSelect={vi.fn()} onOpen={vi.fn()} actions={actions} sort={{ key: 'name', dir: 'asc' }} onSort={vi.fn()} />
    </div>
  );
  const show = (selectedId: string | null, n?: number) => {
    const { wrapper } = testQueryClient();
    return render(list(selectedId, n), { wrapper });
  };
  const shown = () => Array.from(document.querySelectorAll<HTMLElement>('[data-item-id]')).map((e) => Number(e.dataset.itemId!.slice(2)));
  /** A 440 px high view of 44 px rows, scrolled to `top`. */
  function scrollTo(top: number) {
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
      if (this.tagName === 'TBODY') return new DOMRect(0, -top, 800, 44_000);
      return new DOMRect(0, 0, 800, this.tagName === 'TR' ? 44 : 440);
    });
    act(() => { fireEvent.scroll(screen.getByTestId('scroller')); });
  }

  it('renders only the rows near the visible part', () => {
    show(null);
    scrollTo(0);
    expect(shown().length).toBeLessThan(40);
    scrollTo(500 * 44);
    const rows = shown();
    expect(rows[0]).toBe(0); // the only one Tab can reach while nothing has focus
    expect(rows).toEqual([0, ...Array.from({ length: rows.length - 1 }, (_, i) => rows[1] + i)]);
    expect(rows[1]).toBeLessThanOrEqual(490);
    expect(rows.at(-1)).toBeGreaterThanOrEqual(520);
    expect(rows.length).toBeLessThan(60);
    expect(document.querySelector('[data-item-id="f_500"]')).toHaveAttribute('aria-rowindex', '502');
    expect(screen.getByRole('grid')).toHaveAttribute('aria-rowcount', '1001');
  });

  it('keeps the focused row, and its focus, however far the list is scrolled', () => {
    show('f_300');
    scrollTo(300 * 44);
    const row = document.querySelector<HTMLElement>('[data-item-id="f_300"]')!;
    row.focus();
    for (const top of [0, 900 * 44, 310 * 44, 290 * 44]) {
      scrollTo(top);
      expect(document.activeElement).toBe(row);
    }
  });

  it('keeps the dragged row until the drag has ended', () => {
    const dnd = { onDragStart: vi.fn(), onDragEnd: vi.fn(), target: () => ({}) };
    const { wrapper } = testQueryClient();
    render(<div data-testid="scroller" style={{ overflowY: 'auto' }}>
      <FileList items={items} label="Files" selectedId={null} onSelect={vi.fn()} onOpen={vi.fn()} actions={actions} dnd={dnd} sort={{ key: 'name', dir: 'asc' }} onSort={vi.fn()} />
    </div>, { wrapper });
    scrollTo(0);
    fireEvent.dragStart(document.querySelector('[data-item-id="f_3"]')!);
    scrollTo(800 * 44);
    fireEvent.dragEnd(document.querySelector('[data-item-id="f_3"]')!);
    expect(dnd.onDragEnd).toHaveBeenCalled();
    expect(shown()).not.toContain(3);
  });

  it('renders shorter lists completely', () => {
    show(null, WINDOW_MIN_ITEMS - 1);
    expect(shown()).toHaveLength(WINDOW_MIN_ITEMS - 1);
  });
});
