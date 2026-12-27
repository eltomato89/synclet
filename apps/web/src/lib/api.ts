import type { AuthResponse, SyncErrorBody, SyncItem } from '@synclet/shared';

let accessToken: string | null = null;
let session: AuthResponse | null = null;
let refreshing: Promise<boolean> | null = null;
const listeners = new Set<(r: AuthResponse | null) => void>();

export function setAccessToken(t: string | null) { accessToken = t; if (!t) session = null; }
export function getAccessToken() { return accessToken; }
/** Stores a session obtained by signing in (login, setup), or `null` at its end. */
export function setSession(r: AuthResponse | null) { session = r; accessToken = r?.accessToken ?? null; }
/** The last session seen by this tab (from login, setup or refresh), if any. */
export function getSession() { return session; }
export function onAuthChange(fn: (r: AuthResponse | null) => void) { listeners.add(fn); return () => listeners.delete(fn); }

export class ApiError extends Error {
  constructor(readonly status: number, readonly code: string, message: string, readonly item?: SyncItem) { super(message); }
}

/** True for errors that say nothing about the session: server unreachable or failing (5xx). */
export function isTransientError(e: unknown): e is ApiError {
  return e instanceof ApiError && (e.code === 'network' || e.code === 'server_error');
}

function emit(r: AuthResponse | null) {
  setSession(r);
  listeners.forEach((l) => l(r));
}

// ---------------------------------------------------------------------------------------------
// Cross-tab coordination. The server rotates the refresh token on every use, so refreshes are
// serialised with a Web Lock (plain http has none; the server then tolerates concurrent refreshes for
// a few seconds). Logins and logouts are announced on a BroadcastChannel. It carries signals only,
// never a token: every script of this origin can listen, including the pages of a Document Server
// below /documentserver. After a login each tab fetches its own session with the refresh cookie.
// ---------------------------------------------------------------------------------------------
const CHANNEL_NAME = 'synclet-auth';
const LOCK_NAME = 'synclet-refresh';
/** A login announced this recently before our own sign-in attempt has already set a session cookie. */
const RECENT_LOGIN_MS = 5_000;

type AuthMessage = { type: 'login' } | { type: 'logout' };

/** When another tab last announced a login (0 = never, or logged out since). */
let otherTabLoginAt = 0;
const channel: BroadcastChannel | null = typeof BroadcastChannel === 'undefined' ? null : new BroadcastChannel(CHANNEL_NAME);
channel?.addEventListener('message', (e: MessageEvent<AuthMessage>) => {
  const msg = e.data;
  if (msg?.type === 'login') {
    otherTabLoginAt = Date.now();
    // No AuthProvider, e.g. on a public share page: this tab must leave the session alone.
    if (listeners.size === 0) return;
    // A refresh already running may have sent the cookie this login has just replaced: run after it.
    const running: Promise<unknown> = refreshing ?? Promise.resolve();
    void running.catch(() => {}).then(refresh).catch(() => { /* transient: the next request retries */ });
  } else if (msg?.type === 'logout') {
    otherTabLoginAt = 0;
    emit(null);
  }
});

function post(msg: AuthMessage) {
  try { channel?.postMessage(msg); } catch { /* channel closed */ }
}

/** Tells other tabs that this one signed in (login, setup, forward-auth). */
export function broadcastLogin() { post({ type: 'login' }); }

/** Tells other tabs that the user logged out. */
export function broadcastLogout() {
  otherTabLoginAt = 0;
  post({ type: 'logout' });
}

function withRefreshLock<T>(fn: () => Promise<T>): Promise<T> {
  const locks = typeof navigator !== 'undefined' ? navigator.locks : undefined;
  if (!locks?.request) return fn(); // fallback: per-tab single-flight only
  return locks.request(LOCK_NAME, fn) as Promise<T>;
}

/**
 * Obtains a new access token with the refresh cookie.
 * Resolves `true` on success, `false` when the session is gone (401/403: listeners get `null`).
 * Rejects with ApiError `network` / `server_error` on transient failures; the session is kept.
 */
async function refresh(): Promise<boolean> {
  refreshing ??= withRefreshLock(requestRefresh).finally(() => { refreshing = null; });
  return refreshing;
}

/** An unanswered sign-out counts as failed after this time. */
const LOGOUT_TIMEOUT_MS = 15_000;

/**
 * Ends the session on the server; only the server can revoke and clear the httpOnly refresh cookie.
 * Runs after a refresh in progress (here or in another tab), which would replace that cookie.
 * Rejects when the server did not confirm: the session is then still valid.
 */
export async function endSession(): Promise<void> {
  await refreshing?.catch(() => { /* transient: the sign-out request finds out itself */ });
  await withRefreshLock(() => api('/auth/logout', { method: 'POST', signal: AbortSignal.timeout(LOGOUT_TIMEOUT_MS) }));
}

/** The refresh request itself; the caller holds the refresh lock. */
async function requestRefresh(): Promise<boolean> {
  let res: Response;
  try {
    res = await fetch('/api/auth/refresh', { method: 'POST', credentials: 'include' });
  } catch (e) {
    throw new ApiError(0, 'network', e instanceof Error ? e.message : 'network error');
  }
  if (res.status === 401 || res.status === 403) { emit(null); return false; }
  if (!res.ok) throw new ApiError(res.status, 'server_error', res.statusText || 'refresh failed');
  emit((await res.json()) as AuthResponse);
  return true;
}

/**
 * Forward-auth bootstrap: asks the server to sign in with the identity headers of the trusted reverse
 * proxy (`POST /auth/forward`). Every success creates a new server session, so callers use it only
 * when no session exists. Runs under the refresh lock, so tabs loading at the same time create one
 * session: a tab that waited uses the session cookie another tab has just obtained.
 * Resolves `true` when signed in, `false` otherwise (proxy headers missing/untrusted, network error).
 */
export async function forwardLogin(): Promise<boolean> {
  const requestedAt = Date.now();
  return withRefreshLock(async () => {
    if (otherTabLoginAt >= requestedAt - RECENT_LOGIN_MS) return requestRefresh().catch(() => false);
    let res: Response;
    try {
      res = await fetch('/api/auth/forward', { method: 'POST', credentials: 'include' });
    } catch {
      return false;
    }
    if (!res.ok) return false;
    const body = (await res.json().catch(() => null)) as AuthResponse | null;
    if (!body?.accessToken) return false;
    emit(body);
    broadcastLogin();
    return true;
  });
}

/**
 * Sends an API request with the session's access token, renewing an expired one once.
 * Resolves for successful responses only; everything else rejects with ApiError (or AbortError).
 */
export async function apiFetch(path: string, init: RequestInit & { json?: unknown } = {}, retried = false): Promise<Response> {
  const { json, headers, ...rest } = init;
  let res: Response;
  try {
    res = await fetch(`/api${path}`, {
      credentials: 'include',
      ...rest,
      headers: {
        ...(json !== undefined ? { 'Content-Type': 'application/json' } : {}),
        ...(accessToken ? { Authorization: `Bearer ${accessToken}` } : {}),
        ...(headers as Record<string, string>),
      },
      ...(json !== undefined ? { body: JSON.stringify(json) } : {}),
    });
  } catch (e) {
    if (e instanceof DOMException && e.name === 'AbortError') throw e;
    throw new ApiError(0, 'network', e instanceof Error ? e.message : 'network error');
  }
  if (res.status === 401 && !retried && !path.startsWith('/auth/')) {
    if (await refresh()) return apiFetch(path, init, true);
  }
  if (!res.ok) {
    const body = (await res.json().catch(() => ({}))) as Partial<SyncErrorBody>;
    const fallbackCode = res.status >= 500 ? 'server_error' : 'unknown';
    throw new ApiError(res.status, body.code ?? fallbackCode, body.message ?? res.statusText, body.item);
  }
  return res;
}

export async function api<T>(path: string, init: RequestInit & { json?: unknown } = {}): Promise<T> {
  const res = await apiFetch(path, init);
  if (res.status === 204) return undefined as T;
  return (await res.json()) as T;
}

export { refresh as refreshSession };
