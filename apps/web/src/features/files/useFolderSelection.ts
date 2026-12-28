import type { SyncItem } from '@synclet/shared';
import { type MouseEvent, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { MultiSelect } from './FileList';
import { type SelectionAction, useSelection } from './selection';

/** The list and grid share one focused item, any number of selected items and touch selection mode. */
export function useFolderSelection(items: SyncItem[]) {
  const viewRef = useRef<HTMLDivElement>(null);
  const focusAfterRender = useRef<string | null>(null);
  const order = useMemo(() => items.map((i) => i.id), [items]);
  const sel = useSelection(order);
  // Checkbox selection mode (touch taps toggle): started by a checkbox, ended when the selection is
  // replaced (plain click, `only`, clear) or becomes empty.
  const [checking, setChecking] = useState(false);
  useEffect(() => { if (sel.count === 0) setChecking(false); }, [sel.count]);
  const dispatch = useCallback((a: SelectionAction) => {
    if (a.type === 'only' || a.type === 'clear' || (a.type === 'click' && !a.toggle)) setChecking(false);
    sel.dispatch(a);
  }, [sel.dispatch]);
  const focusId = sel.state.focus;
  const focusRef = useRef(focusId);
  focusRef.current = focusId;
  const selectedItems = useMemo(() => items.filter((i) => sel.state.selected.has(i.id)), [items, sel.state.selected]);
  /** Selects just `item` unless it is part of the selection already (menus, right-click). */
  const select = (item: SyncItem) => { if (!sel.isSelected(item.id)) dispatch({ type: 'only', id: item.id }); };

  const itemEl = (id: string) => viewRef.current?.querySelector<HTMLElement>(`[data-item-id="${CSS.escape(id)}"]`);
  /** Moves DOM focus to an item (later, when it is not rendered yet). */
  const focusEl = useCallback((id: string) => {
    const el = itemEl(id);
    if (el) { el.focus({ preventScroll: true }); el.scrollIntoView({ block: 'nearest' }); }
    else focusAfterRender.current = id;
  }, []);
  /** Selects only `id` and focuses it (created, revealed, after a dialog). */
  const focusItem = useCallback((id: string) => { dispatch({ type: 'only', id }); focusEl(id); }, [dispatch, focusEl]);
  useEffect(() => {
    const id = focusAfterRender.current;
    const el = id ? itemEl(id) : null;
    if (el) { focusAfterRender.current = null; el.focus({ preventScroll: true }); el.scrollIntoView({ block: 'nearest' }); }
  });
  /** After a dialog closes, focus goes back to the focused item (the selection stays) so the keyboard keeps working. */
  const restoreFocus = () => {
    const f = focusRef.current;
    if (f) focusEl(f);
    else viewRef.current?.querySelector<HTMLElement>('[data-item-id]')?.focus({ preventScroll: true });
  };

  const multi: MultiSelect = {
    isSelected: sel.isSelected, count: sel.count, selecting: checking && sel.count > 0, total: items.length,
    onClick: (item, m) => dispatch({ type: 'click', id: item.id, toggle: m.toggle, range: m.range }),
    onCheck: (item, range) => { dispatch({ type: 'click', id: item.id, toggle: true, range }); setChecking(true); },
    onCheckAll: () => {
      if (sel.count === items.length) dispatch({ type: 'clear' });
      else { dispatch({ type: 'all' }); setChecking(true); }
    },
  };
  function onBackgroundClick(e: MouseEvent) {
    if (!(e.target as HTMLElement).closest('[data-item-id], button, [role="menu"]')) dispatch({ type: 'clear' });
  }

  return { viewRef, focusId, focusEl, focusItem, restoreFocus, dispatch, selectedItems, select, multi, onBackgroundClick };
}
