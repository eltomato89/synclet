/** Error response of a download; `status` 0 and `code` `unknown` when its body could not be read. */
export interface DownloadFailure { status: number; code: string; message: string }

/** A slow ZIP may take a while to answer; removing its frame earlier would cancel it. */
const FRAME_LIFETIME_MS = 10 * 60_000;

/**
 * Starts a download in a hidden frame. An attachment never loads as a document, so the browser
 * saves it and nothing else happens; an error response does load, inside the frame, and is
 * reported to `onError` instead of replacing the app. Works for one-time URLs, which a probe
 * request would use up.
 */
function start(url: string, onError: (e: DownloadFailure) => void): void {
  const frame = document.createElement('iframe');
  frame.hidden = true;
  const timer = window.setTimeout(() => frame.remove(), FRAME_LIFETIME_MS);
  frame.addEventListener('load', () => {
    let doc: Document | null = null;
    try { doc = frame.contentDocument; } catch { /* the browser's own error page */ }
    if (doc?.URL === 'about:blank') return; // the empty frame, not an answer
    const failure = readFailure(doc);
    window.clearTimeout(timer);
    frame.remove();
    onError(failure);
  });
  frame.src = url;
  document.body.append(frame);
}

function parseBody(text: string): { statusCode?: unknown; code?: unknown; message?: unknown } | null {
  try { return JSON.parse(text); } catch { return null; } // null: not an error of the server's API
}

function readFailure(doc: Document | null): DownloadFailure {
  const body = parseBody(doc?.body?.textContent ?? '');
  return {
    status: typeof body?.statusCode === 'number' ? body.statusCode : 0,
    code: typeof body?.code === 'string' ? body.code : 'unknown',
    message: typeof body?.message === 'string' ? body.message : 'download failed',
  };
}

/** An object, so tests can replace `start`. */
export const downloads = { start };
