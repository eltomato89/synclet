import type { PublicShareEntry } from '@synclet/shared';
import { fetchPreviewText } from '@/features/preview/remote-text';
import { extOf, isRasterSafe, type PreviewKind, type PreviewSource as ViewerSource } from '@/features/preview/source';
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

/**
 * Preview kinds and languages by extension: the server's rule (preview-kind.ts), which signed-in
 * users get with each item but share entries lack. preview.test.ts compares the two.
 */
const LANGUAGES = new Map(Object.entries({
  ts: 'typescript', tsx: 'typescript', js: 'javascript', jsx: 'javascript', json: 'json',
  py: 'python', go: 'go', rs: 'rust', java: 'java', kt: 'kotlin', swift: 'swift',
  c: 'c', h: 'c', cpp: 'cpp', cs: 'csharp', rb: 'ruby', php: 'php', sh: 'bash',
  yml: 'yaml', yaml: 'yaml', toml: 'ini', xml: 'xml', html: 'xml', css: 'css', sql: 'sql',
}));
const EXTENSIONS: Partial<Record<PreviewKind, string[]>> = {
  image: ['jpg', 'jpeg', 'png', 'gif', 'webp', 'avif', 'heic', 'heif', 'tif', 'tiff', 'bmp', 'svg'],
  pdf: ['pdf'],
  markdown: ['md', 'markdown'],
  text: ['txt', 'log', 'csv', 'tsv', 'ini', 'conf'],
  code: [...LANGUAGES.keys()],
  video: ['mp4', 'm4v', 'mov', 'webm', 'mkv'],
  audio: ['mp3', 'm4a', 'aac', 'wav', 'flac', 'ogg', 'opus'],
};
const BY_EXT = new Map(Object.entries(EXTENSIONS).flatMap(([kind, exts]) => exts.map((e) => [e, kind as PreviewKind])));

/** Preview kind of a file from its extension (the MIME type is a fallback for unknown ones). */
export function previewKind(name: string, mime: string | null): PreviewKind {
  const byExt = BY_EXT.get(extOf(name));
  if (byExt) return byExt;
  if (mime === 'text/plain') return 'text';
  if (mime === 'text/markdown') return 'markdown';
  if (mime === 'application/pdf') return 'pdf';
  if (mime?.startsWith('video/')) return 'video';
  if (mime?.startsWith('audio/')) return 'audio';
  return 'none';
}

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
    language: LANGUAGES.get(extOf(entry.name)),
    loadText: (signal) => fetchPreviewText(urls.content(entry.id), entry.size, signal),
  };
}
