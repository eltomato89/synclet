// Control characters and backslashes: browsers drop or rewrite them in URLs (`/\t/host` becomes `//host`).
const BAD_CHARS = /[\u0000-\u001f\u007f\\]/;

/**
 * Only same-origin absolute paths are accepted as post-login targets (no open redirects); the result
 * is normalized. Same rules as the server's `safeReturnPath`.
 */
export function safeNext(next: string | null | undefined, fallback = '/files'): string {
  if (!next || !next.startsWith('/') || next.startsWith('//') || BAD_CHARS.test(next)) return fallback;
  let url: URL;
  try { url = new URL(next, window.location.origin); } catch { return fallback; }
  // `/.//host` is only `//host` once the dot segments are resolved.
  if (url.origin !== window.location.origin || url.pathname.startsWith('//')) return fallback;
  if (url.pathname.startsWith('/login') || url.pathname.startsWith('/setup')) return fallback;
  return url.pathname + url.search + url.hash;
}
