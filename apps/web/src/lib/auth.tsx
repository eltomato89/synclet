import type { AuthResponse, LoginMethods, PublicUser, SetupStatus } from '@synclet/shared';
import { useQueryClient } from '@tanstack/react-query';
import { createContext, type ReactNode, useCallback, useContext, useEffect, useRef, useState } from 'react';
import {
  api, broadcastLogin, broadcastLogout, endSession, forwardLogin, getSession, isTransientError, onAuthChange, refreshSession, setSession,
} from './api';
import { forgetUserData } from './session-teardown';

/** `error`: the server could not be reached (or failed) while checking the session; offer a retry. */
type Status = 'loading' | 'anonymous' | 'authenticated' | 'needs-setup' | 'error';
interface AuthCtx {
  user: PublicUser | null;
  status: Status;
  login(login: string, password: string): Promise<void>;
  /** Rejects when the server could not end the session: the user is then still signed in. */
  logout(): Promise<void>;
  completeSetup(input: { setupToken: string; username: string; displayName: string; email?: string; password: string }): Promise<void>;
  /** Re-runs the initial session check (after `error`, or when setup turned out to be done already). */
  retry(): void;
}
const Ctx = createContext<AuthCtx | null>(null);

type ProbeResult = 'needs-setup' | 'anonymous' | 'authenticated' | 'error';

// The initial session probe runs once per page load. React StrictMode mounts effects twice in dev;
// two refresh calls would rotate the refresh token twice and trip reuse detection on the server.
let bootstrap: Promise<ProbeResult> | null = null;
/** Forward-auth is tried at most once per page load (each success creates a server session). */
let forwardTried = false;

function probeSession(): Promise<ProbeResult> {
  bootstrap ??= (async (): Promise<ProbeResult> => {
    const s = await api<SetupStatus>('/setup/status');
    if (s.needsSetup) return 'needs-setup';
    if (await refreshSession()) return 'authenticated';
    return (await tryForwardAuth()) ? 'authenticated' : 'anonymous';
  })().catch((e: unknown): ProbeResult => (isTransientError(e) ? 'error' : 'anonymous'));
  return bootstrap;
}

/**
 * Only when the refresh probe found no session: if the server trusts a reverse proxy's identity
 * headers, sign in with them. Any failure just means "not signed in" (the login page follows).
 */
async function tryForwardAuth(): Promise<boolean> {
  if (forwardTried) return false;
  const methods = await api<LoginMethods>('/auth/methods').catch(() => null);
  if (!methods?.forwardAuth) return false;
  forwardTried = true;
  return forwardLogin();
}

/** Test hook: forget the memoised probe. */
export function resetSessionProbe() { bootstrap = null; forwardTried = false; }

export function AuthProvider({ children }: { children: ReactNode }) {
  const [user, setUser] = useState<PublicUser | null>(null);
  const [status, setStatus] = useState<Status>('loading');
  const [attempt, setAttempt] = useState(0);
  const qc = useQueryClient();
  const userId = useRef<string | null>(null);
  const accept = useCallback((r: AuthResponse | null) => {
    const next = r?.user.id ?? null;
    // Before the token is dropped: cancelled uploads still tell the server to discard their data.
    if (userId.current !== null && userId.current !== next) forgetUserData(qc);
    userId.current = next;
    setSession(r);
    // Leaving the app routes and coming back mounts a new provider: it must not see the state before the sign-in.
    if (r) bootstrap = Promise.resolve('authenticated');
    setUser(r?.user ?? null);
    setStatus(r ? 'authenticated' : 'anonymous');
  }, [qc]);

  useEffect(() => {
    const off = onAuthChange(accept);
    return () => { off(); };
  }, [accept]);

  useEffect(() => {
    let alive = true;
    void probeSession().then((s) => {
      if (!alive) return;
      if (s === 'authenticated') {
        const current = getSession();
        if (current) accept(current);
        else setStatus('anonymous');
      } else {
        setStatus(s);
      }
    });
    return () => { alive = false; };
  }, [accept, attempt]);

  const establish = (r: AuthResponse) => { accept(r); broadcastLogin(); };

  const value: AuthCtx = {
    user, status,
    login: async (login, password) => establish(await api<AuthResponse>('/auth/login', { method: 'POST', json: { login, password } })),
    logout: async () => {
      await endSession();
      accept(null);
      broadcastLogout();
    },
    completeSetup: async (input) => establish(await api<AuthResponse>('/setup', { method: 'POST', json: input })),
    retry: () => {
      bootstrap = null;
      setStatus('loading');
      setAttempt((a) => a + 1);
    },
  };
  return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}

export function useAuth(): AuthCtx {
  const v = useContext(Ctx);
  if (!v) throw new Error('useAuth outside AuthProvider');
  return v;
}
