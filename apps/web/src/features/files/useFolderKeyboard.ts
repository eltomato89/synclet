import type { SyncItem } from '@synclet/shared';
import { type KeyboardEvent, useEffect, useRef } from 'react';
import type { BulkActions } from './bulk';
import type { ItemActions } from './FileActions';
import type { useFolderSelection } from './useFolderSelection';

interface FolderKeyboardOptions {
  items: SyncItem[];
  view: 'list' | 'grid';
  selection: Pick<ReturnType<typeof useFolderSelection>, 'viewRef' | 'dispatch' | 'focusId' | 'focusEl' | 'selectedItems'>;
  actions: Pick<ItemActions, 'open' | 'preview' | 'rename' | 'remove'>;
  bulk: Pick<BulkActions, 'copy' | 'remove'>;
  paste: () => void;
}

function gridColumns(view: HTMLDivElement): number {
  const els = view.querySelectorAll<HTMLElement>('[data-item-id]');
  if (els.length === 0) return 1;
  const top = els[0].offsetTop;
  let n = 0;
  for (const el of els) { if (el.offsetTop !== top) break; n++; }
  return Math.max(1, n);
}

/** Listing shortcuts and their document-level fallback when the folder has no focused row. */
export function useFolderKeyboard({ items, view, selection, actions, bulk, paste }: FolderKeyboardOptions) {
  const { viewRef, dispatch, focusId, focusEl, selectedItems } = selection;

  function onKeyDown(e: KeyboardEvent<HTMLDivElement>) {
    const target = e.target as HTMLElement;
    // Ignore keys from portalled menus/dialogs (React bubbles them here) and from controls in rows.
    if (!e.currentTarget.contains(target) || target.closest('button:not([data-slot="checkbox"]), input, textarea, [role="menu"]')) return;
    if (e.altKey) return;
    // A checkbox handles Space/Enter itself (it should not have focus, but never act twice).
    if ((e.key === ' ' || e.key === 'Enter') && target.closest('[data-slot="checkbox"]')) return;
    const mod = e.metaKey || e.ctrlKey;
    const idx = items.findIndex((i) => i.id === focusId);
    const cur = idx >= 0 ? items[idx] : null;
    const cols = view === 'grid' ? gridColumns(e.currentTarget) : 1;
    /** Arrows: plain moves the selection, Shift extends it, ⌘/Ctrl moves only the focus. */
    const nav = (i: number) => {
      if (!items.length) return;
      const id = items[Math.min(items.length - 1, Math.max(0, i))].id;
      dispatch({ type: 'move', to: id, extend: e.shiftKey, focusOnly: mod && !e.shiftKey });
      focusEl(id);
    };
    switch (e.key) {
      case 'ArrowDown': nav(idx < 0 ? 0 : idx + cols); break;
      case 'ArrowUp': nav(idx < 0 ? 0 : idx - cols); break;
      case 'ArrowRight': if (view !== 'grid') return; nav(idx + 1); break;
      case 'ArrowLeft': if (view !== 'grid') return; nav(idx < 0 ? 0 : idx - 1); break;
      case 'Home': nav(0); break;
      case 'End': nav(items.length - 1); break;
      case 'a': case 'A': if (!mod) return; dispatch({ type: 'all' }); break;
      case 'c': case 'C': if (!mod) return; bulk.copy(); break;
      case 'v': case 'V': if (!mod) return; paste(); break;
      case 'Enter': if (!cur || mod) return; actions.open(cur); break;
      case ' ':
        if (mod) { dispatch({ type: 'toggleFocus' }); break; }
        if (cur?.type !== 'file' || !actions.preview) return;
        actions.preview(cur);
        break;
      case 'F2': if (!cur || mod) return; actions.rename(cur); break;
      case 'Delete': case 'Backspace': {
        // Acts on the selection only: none selected, nothing to delete.
        if (selectedItems.length >= 2) { bulk.remove(); break; }
        const one = selectedItems.length === 1 ? selectedItems[0] : null;
        if (!one) return;
        actions.remove(one);
        break;
      }
      case 'Escape': if (selectedItems.length === 0) return; dispatch({ type: 'clear' }); break;
      default: return;
    }
    e.preventDefault();
  }

  // ⌘A / ⌘V also when nothing in the listing has focus (the body after opening a folder, an empty
  // folder). Keys the listing handled itself (default prevented, or from inside it) are left alone,
  // as are fields, open dialogs and menus.
  const pageKeys = useRef({ selectAll: () => {}, paste });
  pageKeys.current = { selectAll: () => { if (items.length) dispatch({ type: 'all' }); }, paste };
  useEffect(() => {
    const onDocKeyDown = (e: globalThis.KeyboardEvent) => {
      if (e.defaultPrevented || e.altKey || e.shiftKey || !(e.metaKey || e.ctrlKey)) return;
      const key = e.key.toLowerCase();
      if (key !== 'a' && key !== 'v') return;
      const target = e.target instanceof HTMLElement ? e.target : null;
      if (target && (viewRef.current?.contains(target) || target.isContentEditable || target.closest('input, textarea, select, [role="dialog"], [role="alertdialog"], [role="menu"]'))) return;
      if (document.querySelector('[role="dialog"], [role="alertdialog"], [role="menu"]')) return;
      e.preventDefault();
      if (key === 'a') pageKeys.current.selectAll();
      else pageKeys.current.paste();
    };
    document.addEventListener('keydown', onDocKeyDown);
    return () => document.removeEventListener('keydown', onDocKeyDown);
  }, [viewRef]);

  return onKeyDown;
}
