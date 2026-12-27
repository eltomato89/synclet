import type { PublicShareEntry } from '@synclet/shared';
import { fetchPreviewText } from '@/features/preview/remote-text';
import type { PreviewKind, PreviewSource as ViewerSource } from '@/features/preview/source';
import { shareUrls } from './api';

/**
 * Preview adapter
 * ===============
 * Viewers never build URLs themselves. They receive a `PreviewSource`, which says what kind of
 * file it is and where its bytes and thumbnails come from. This one points at
 * `/api/public/shares/:token/...`; it extends the source of the signed-in file browser, so its
 * text, markdown and code viewers work here too (see `viewers` in PreviewViewer.tsx).
 *
 * Security: `contentUrl` is only ever used for media elements, iframes of PDFs, raster images and
 * fetching text, which the viewers escape (text, code) or sanitize (markdown).
 * SVG (and anything else that could run script) is shown through `thumbnailUrl` only.
 */

export interface PreviewSource extends ViewerSource {
  /** Attachment download, or null when the share does not allow downloads. */
  downloadUrl: string | null;
}

const ext = (name: string) => {
  const dot = name.lastIndexOf('.');
  return dot > 0 ? name.slice(dot + 1).toLowerCase() : '';
};

const RASTER = new Set(['png', 'jpg', 'jpeg', 'gif', 'webp', 'avif', 'bmp']);
const IMAGE = new Set([...RASTER, 'svg', 'heic', 'heif', 'tif', 'tiff', 'ico']);
const VIDEO = new Set(['mp4', 'm4v', 'mov', 'webm', 'ogv']);
const AUDIO = new Set(['mp3', 'm4a', 'aac', 'wav', 'flac', 'ogg', 'oga', 'opus']);
const MARKDOWN = new Set(['md', 'markdown']);
const TEXT = new Set(['txt', 'log', 'csv', 'tsv']);
const CODE = new Set([
  'json', 'yaml', 'yml', 'toml', 'xml', 'html', 'htm', 'css', 'scss', 'js', 'mjs', 'cjs', 'ts', 'tsx', 'jsx', 'py', 'rb',
  'go', 'rs', 'java', 'kt', 'swift', 'c', 'h', 'cpp', 'hpp', 'cs', 'php', 'sh', 'zsh', 'bash', 'ps1', 'sql', 'ini', 'conf',
  'cfg', 'lua', 'dart', 'vue', 'svelte',
]);

/** Extension → highlight.js language, as the server reports it for signed-in users (preview-kind.ts). */
const LANGUAGES = new Map(Object.entries({
  ts: 'typescript', tsx: 'typescript', js: 'javascript', jsx: 'javascript', json: 'json',
  py: 'python', go: 'go', rs: 'rust', java: 'java', kt: 'kotlin', swift: 'swift',
  c: 'c', h: 'c', cpp: 'cpp', cs: 'csharp', rb: 'ruby', php: 'php', sh: 'bash',
  yml: 'yaml', yaml: 'yaml', toml: 'ini', xml: 'xml', html: 'xml', css: 'css', sql: 'sql',
}));

/** Preview kind of a file from its name (and mime as a fallback). */
export function previewKind(name: string, mime: string | null): PreviewKind {
  const e = ext(name);
  if (IMAGE.has(e)) return 'image';
  if (VIDEO.has(e)) return 'video';
  if (AUDIO.has(e)) return 'audio';
  if (e === 'pdf') return 'pdf';
  if (MARKDOWN.has(e)) return 'markdown';
  if (CODE.has(e)) return 'code';
  if (TEXT.has(e)) return 'text';
  const m = mime ?? '';
  if (m === 'application/pdf') return 'pdf';
  if (m.startsWith('video/')) return 'video';
  if (m.startsWith('audio/')) return 'audio';
  if (m.startsWith('image/') && m !== 'image/svg+xml') return 'image';
  if (m.startsWith('text/')) return 'text';
  return 'none';
}

export const isRasterSafe = (name: string) => RASTER.has(ext(name));

/**
 * Source of a file inside a public share. `entry.id` is its sync id (for a file share
 * `PublicShareInfo.id`). `hasThumbnail: undefined` means unknown: the thumbnail is tried.
 */
export function publicPreviewSource(
  token: string,
  entry: Pick<PublicShareEntry, 'name' | 'size' | 'mime'> & { id: string; hasThumbnail?: boolean },
  allowDownload: boolean,
): PreviewSource {
  const urls = shareUrls(token);
  return {
    kind: previewKind(entry.name, entry.mime),
    name: entry.name,
    size: entry.size,
    mime: entry.mime,
    contentUrl: urls.content(entry.id),
    downloadUrl: allowDownload ? urls.content(entry.id, { download: true }) : null,
    thumbnailUrl: (size) => (entry.hasThumbnail === false ? null : urls.thumbnail(entry.id, size)),
    rasterSafe: isRasterSafe(entry.name),
    language: LANGUAGES.get(ext(entry.name)),
    loadText: (signal) => fetchPreviewText(urls.content(entry.id), entry.size, signal),
  };
}
