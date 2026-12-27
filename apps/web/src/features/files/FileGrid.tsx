import { Play } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Thumbnail } from '@/features/preview/Thumbnail';
import { formatBytes, formatDate } from '@/lib/format';
import { cn } from '@/lib/utils';
import { ItemMenuButton } from './FileActions';
import { FileIcon, fileKind, FolderBadge, kindStyle } from './FileIcon';
import { itemClick, itemTabIndex, SelectBox, useItemPointer, useItemWindow, type ViewProps } from './FileList';

/** Marks a video thumbnail as playable. */
function PlayBadge() {
  return (
    <span aria-hidden className="absolute bottom-2 left-2 flex size-7 items-center justify-center rounded-full bg-black/55 text-white backdrop-blur-sm">
      <Play className="size-3.5 translate-x-px fill-current" strokeWidth={0} />
    </span>
  );
}

export function FileGrid({ items, label, selectedId, onSelect, onOpen, actions, multi, dnd }: ViewProps) {
  const { i18n } = useTranslation();
  const locale = i18n.language;
  const pointer = useItemPointer();
  const view = useItemWindow<HTMLUListElement>({ items, selectedId, dnd });

  return (
    <ul
      ref={view.ref}
      role="listbox"
      aria-label={label}
      aria-multiselectable={multi ? true : undefined}
      data-view="grid"
      className="grid grid-cols-[repeat(auto-fill,minmax(9.5rem,1fr))] gap-3 px-4 pt-4 md:px-6 md:pt-5"
    >
      {view.render((item, i) => {
        const selected = multi ? multi.isSelected(item.id) : item.id === selectedId;
        return (
          <li
            key={item.id}
            role="option"
            data-item-id={item.id}
            aria-selected={selected}
            aria-setsize={items.length}
            aria-posinset={i + 1}
            tabIndex={itemTabIndex(item, i, selectedId)}
            onFocus={() => onSelect(item.id)}
            onPointerDown={pointer.onPointerDown}
            onClick={(e) => itemClick(item, e, pointer.isTouch(), onOpen, multi)}
            onDoubleClick={() => onOpen(item)}
            {...view.drag(item)}
            className={cn(
              'group/card relative flex cursor-default flex-col rounded-xl border p-1.5 outline-none select-none transition-colors duration-100',
              'focus-visible:ring-3 focus-visible:ring-ring/50',
              selected ? 'border-primary/40 bg-accent-soft' : 'border-transparent hover:bg-accent/70',
              'data-[drop=over]:border-primary data-[drop=over]:bg-primary/10',
            )}
          >
            <Thumbnail
              item={item}
              folders
              className="aspect-[4/3] overflow-hidden rounded-lg"
              imgClassName={cn('object-cover', item.preview?.kind === 'pdf' && 'object-top')}
              overlay={item.type === 'folder' ? <FolderBadge /> : item.preview?.kind === 'video' && <PlayBadge />}
            >
              <div
                style={kindStyle(fileKind(item))}
                className="flex size-full items-center justify-center bg-(--ft)/8 dark:bg-(--ft)/12"
              >
                <FileIcon item={item} strokeWidth={1.25} className="size-12" />
              </div>
            </Thumbnail>
            {multi && (
              <SelectBox item={item} multi={multi} selected={selected} className="absolute top-2.5 left-2.5 bg-background/90 shadow-sm" />
            )}
            <div className="min-w-0 px-1 pt-2 pb-0.5">
              <div className="truncate text-sm font-medium" title={item.name}>{item.name}</div>
              <div className="truncate text-xs text-muted-foreground tabular-nums">
                {item.type === 'folder' ? formatDate(item.modifiedAt, locale) : formatBytes(item.size, locale)}
              </div>
            </div>
            <ItemMenuButton
              item={item}
              actions={actions}
              className={cn(
                'absolute top-2.5 right-2.5 bg-background/80 backdrop-blur-sm',
                !selected && 'pointer-coarse:opacity-100 opacity-0 group-hover/card:opacity-100',
              )}
            />
          </li>
        );
      }, (key, height) => <li key={key} role="presentation" aria-hidden className="col-span-full" style={{ height }} />)}
    </ul>
  );
}
