import type { SyncItem, VersionWire } from '@synclet/shared';
import { fetchPreviewText } from '@/features/preview/remote-text';
import { isRasterSafe, type PreviewSource } from '@/features/preview/source';
import { versionPreviewUrl } from './queries';

/** Largest PDF the panel pulls into the browser for a preview. */
export const MAX_PDF_BYTES = 50 * 1024 * 1024;

const created = new Set<string>();
let loading = new AbortController();
/** Frees the blob URLs made for PDF previews and stops PDFs still loading (call when the panel closes). */
export function revokeVersionBlobs() {
  loading.abort();
  loading = new AbortController();
  for (const u of created) URL.revokeObjectURL(u);
  created.clear();
}

/** Whether a version of this file can be previewed from its content (no thumbnails exist for versions). */
export function canPreviewVersion(item: Pick<SyncItem, 'name' | 'preview'>): boolean {
  const kind = item.preview?.kind;
  if (!kind || kind === 'none') return false;
  // SVG/HEIC/TIFF/BMP originals are never loaded, and without a thumbnail there is nothing else to show.
  if (kind === 'image') return isRasterSafe(item.name);
  return true;
}

/**
 * Preview source for an old version. `contentUrl` is the version content route with a preview
 * token for this version. That route is an attachment, which an `<iframe>` would download instead of show,
 * so PDFs are fetched and framed from a blob URL; text is fetched and capped.
 */
export async function versionPreviewSource(item: SyncItem, version: VersionWire): Promise<PreviewSource> {
  const { signal } = loading;
  const url = await versionPreviewUrl(item.id, version.id);
  const kind = canPreviewVersion(item) ? item.preview?.kind ?? 'none' : 'none';
  const base: PreviewSource = {
    kind, name: item.name, size: version.size, mime: item.mime,
    contentUrl: url, thumbnailUrl: () => null,
    rasterSafe: kind === 'image' && isRasterSafe(item.name), language: item.preview?.language,
  };
  if (kind === 'pdf') {
    if (version.size > MAX_PDF_BYTES) return { ...base, kind: 'none' };
    const res = await fetch(url, { signal });
    if (!res.ok) throw new Error(`version content ${res.status}`);
    const blob = new Blob([await res.arrayBuffer()], { type: 'application/pdf' });
    signal.throwIfAborted(); // closed meanwhile: nobody would free the URL
    const blobUrl = URL.createObjectURL(blob);
    created.add(blobUrl);
    return { ...base, contentUrl: blobUrl };
  }
  if (kind === 'text' || kind === 'markdown' || kind === 'code') {
    return { ...base, loadText: (signal) => fetchPreviewText(url, version.size, signal) };
  }
  return base;
}
