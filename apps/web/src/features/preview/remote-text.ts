import type { PreviewText } from './source';

/** Largest text pulled into the browser for a preview (as much as the server's preview-text route sends). */
export const MAX_TEXT_BYTES = 256 * 1024;

/** Drops a UTF-8 sequence cut off at the end of `bytes` (a byte-range cap can split a character). */
export function trimIncompleteUtf8(bytes: Uint8Array): Uint8Array {
  const n = bytes.length;
  for (let back = 1; back <= Math.min(3, n); back++) {
    const b = bytes[n - back];
    if ((b & 0xc0) === 0x80) continue; // continuation byte: keep looking for the lead byte
    const need = b >= 0xf0 ? 4 : b >= 0xe0 ? 3 : b >= 0xc0 ? 2 : 1;
    return need > back ? bytes.subarray(0, n - back) : bytes;
  }
  return bytes;
}

export function decode(buf: ArrayBuffer, truncated: boolean): { text: string; encoding: 'utf-8' | 'latin1' } {
  const all = new Uint8Array(buf);
  const bytes = truncated ? trimIncompleteUtf8(all) : all;
  try { return { text: new TextDecoder('utf-8', { fatal: true }).decode(bytes), encoding: 'utf-8' }; } catch {
    return { text: new TextDecoder('latin1').decode(all), encoding: 'latin1' };
  }
}

/** Text of a content URL without a preview-text route (old versions, public shares), cut at {@link MAX_TEXT_BYTES}. */
export async function fetchPreviewText(url: string, size: number, signal: AbortSignal): Promise<PreviewText> {
  const res = await fetch(url, { signal, headers: { Range: `bytes=0-${MAX_TEXT_BYTES - 1}` } });
  if (res.status === 416) return { text: '', truncated: false, encoding: 'utf-8' }; // empty file: no byte 0
  if (!res.ok) throw new Error(`content ${res.status}`);
  const buf = (await res.arrayBuffer()).slice(0, MAX_TEXT_BYTES);
  const truncated = size > MAX_TEXT_BYTES;
  return { ...decode(buf, truncated), truncated };
}
