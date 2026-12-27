import { createContext, type MouseEvent, useCallback, useContext } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { downloads } from '@/lib/download';
import { errorFrom, PublicError } from './api';

/** Receives errors that concern the whole link (404 / 410 / 401 password), see gate.ts. */
export const ShareErrorContext = createContext<(e: unknown) => void>(() => {});

/**
 * Checks that a single-file download would succeed, by asking for its first byte
 * (`Range: bytes=0-0`). Resolves null when it would, the error otherwise. The body is not read.
 */
export async function probeDownload(url: string): Promise<PublicError | null> {
  const ac = new AbortController();
  try {
    const res = await fetch(url, { credentials: 'same-origin', headers: { Range: 'bytes=0-0' }, signal: ac.signal });
    if (res.ok) return null; // 206, or 200 from a server ignoring Range (aborted below)
    // An empty file has no byte 0: 416 means the file is there and downloadable.
    if (res.status === 416) return null;
    const body = await res.json().catch(() => null);
    return errorFrom(res.status, body, res.headers.get('Retry-After'), res.statusText);
  } catch (e) {
    return new PublicError(0, 'network', e instanceof Error ? e.message : 'network error');
  } finally {
    ac.abort();
  }
}

/** Starts a download of `url` (attachment disposition: the page stays). */
function startDownload(url: string) {
  const a = document.createElement('a');
  a.href = url;
  a.download = '';
  document.body.append(a);
  a.click();
  a.remove();
}

export function downloadErrorKey(e: PublicError): string {
  if (e.status === 429 || e.code === 'rate_limited' || e.code === 'busy') return 'publicShare.downloadErrors.rateLimited';
  if (e.status === 403) return 'publicShare.downloadErrors.forbidden';
  if (e.status === 404) return 'publicShare.downloadErrors.notFound';
  if (e.code === 'network') return 'publicShare.downloadErrors.network';
  return 'publicShare.downloadErrors.unknown';
}

/** Clicks that mean "open in new tab" etc. */
const keepsDefault = (e: MouseEvent) => e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey;

function useReportDownloadError() {
  const { t } = useTranslation();
  const onShareError = useContext(ShareErrorContext);
  return useCallback((err: PublicError) => {
    // 404 here is this file or folder (deleted or moved out); a gone link shows up on the next listing.
    if (err.status === 410 || err.code === 'share_password_required') onShareError(err);
    else toast.error(t(downloadErrorKey(err)));
  }, [onShareError, t]);
}

/** Downloads a single file after probing it, like the links of `useProbedDownload`. */
export function useFileDownload() {
  const report = useReportDownloadError();
  return useCallback((url: string) => {
    void probeDownload(url).then((err) => { if (err) report(err); else startDownload(url); });
  }, [report]);
}

/**
 * Click handlers for single-file download links (`<a href download>`): probes first and reports
 * 403 / 429 / 503 / network errors in the page instead of letting the browser save the JSON
 * error body. Link-level errors (gone, expired, locked) go to the page's gate.
 * ZIP links are not probed (that would start building the archive), see `useZipDownload`.
 * Usage: `onClick={probed(size)}`; empty files skip the probe (nothing to range over).
 */
export function useProbedDownload() {
  const download = useFileDownload();
  return useCallback((size: number) => (e: MouseEvent<HTMLAnchorElement>) => {
    e.stopPropagation();
    if (size === 0) return; // plain download
    if (keepsDefault(e)) return;
    e.preventDefault();
    download(e.currentTarget.href);
  }, [download]);
}

/** Click handler for ZIP links: downloads in a hidden frame, where an error response can be read and reported. */
export function useZipDownload() {
  const report = useReportDownloadError();
  return useCallback((e: MouseEvent<HTMLAnchorElement>) => {
    if (keepsDefault(e)) return;
    e.preventDefault();
    downloads.start(e.currentTarget.href, (f) => report(errorFrom(f.status, f, null)));
  }, [report]);
}
