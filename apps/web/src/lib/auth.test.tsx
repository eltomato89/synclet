import { act, cleanup, render, screen } from '@testing-library/react';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { closeChannelsAfterEach } from '@/test/channels';
import '@/lib/i18n';
import { testQueryClient } from '@/test/query';
import { AUTH, json, methods, routeFetch, unauthorized } from '@/test/fetch';

closeChannelsAfterEach();

let authMod: typeof import('./auth');

beforeEach(async () => {
  vi.resetModules();
  authMod = await import('./auth');
});
afterEach(() => { cleanup(); vi.restoreAllMocks(); });

function Status() {
  const { status, retry } = authMod.useAuth();
  return <button onClick={retry}>{status}</button>;
}

function renderStatus() {
  const { qc, wrapper: Wrapper } = testQueryClient();
  render(<Wrapper><authMod.AuthProvider><Status /></authMod.AuthProvider></Wrapper>);
  return qc;
}

describe('initial session probe', () => {
  it('shows a retry state (not anonymous) when the server is unreachable, and recovers on retry', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockRejectedValueOnce(new TypeError('Failed to fetch'));
    renderStatus();
    expect(await screen.findByText('error')).toBeInTheDocument();

    fetchMock
      .mockResolvedValueOnce(json(200, { needsSetup: false }))
      .mockResolvedValueOnce(json(200, { accessToken: 't', user: { id: 'u1', username: 'jens', displayName: 'Jens', email: null, role: 'admin' } }));
    await act(async () => { screen.getByText('error').click(); });
    expect(await screen.findByText('authenticated')).toBeInTheDocument();
  });

  it('treats 5xx from /auth/refresh as error, not as logged out', async () => {
    routeFetch({ 'GET /api/setup/status': json(200, { needsSetup: false }), 'POST /api/auth/refresh': new Response('', { status: 502 }) });
    renderStatus();
    expect(await screen.findByText('error')).toBeInTheDocument();
  });

  it('reports anonymous when refresh returns 401', async () => {
    routeFetch({ 'GET /api/setup/status': json(200, { needsSetup: false }), 'POST /api/auth/refresh': unauthorized(), 'GET /api/auth/methods': methods() });
    renderStatus();
    expect(await screen.findByText('anonymous')).toBeInTheDocument();
  });
});

describe('forward-auth bootstrap', () => {
  const base = { 'GET /api/setup/status': json(200, { needsSetup: false }) };

  it('signs in through the proxy when the refresh probe found no session', async () => {
    const f = routeFetch({
      ...base, 'POST /api/auth/refresh': unauthorized(), 'GET /api/auth/methods': methods({ forwardAuth: true }),
      'POST /api/auth/forward': json(200, AUTH),
    });
    renderStatus();
    expect(await screen.findByText('authenticated')).toBeInTheDocument();
    expect(f.calls.map((c) => `${c.method} ${c.path}`)).toEqual([
      'GET /api/setup/status', 'POST /api/auth/refresh', 'GET /api/auth/methods', 'POST /api/auth/forward',
    ]);
  });

  it('does not create a new session when the refresh cookie still works', async () => {
    const f = routeFetch({ ...base, 'POST /api/auth/refresh': json(200, AUTH), 'POST /api/auth/forward': json(200, AUTH) });
    renderStatus();
    expect(await screen.findByText('authenticated')).toBeInTheDocument();
    expect(f.count('POST /api/auth/forward')).toBe(0);
    expect(f.count('GET /api/auth/methods')).toBe(0);
  });

  it('stays anonymous without calling the proxy endpoint when forward-auth is off', async () => {
    const f = routeFetch({ ...base, 'POST /api/auth/refresh': unauthorized(), 'GET /api/auth/methods': methods(), 'POST /api/auth/forward': json(200, AUTH) });
    renderStatus();
    expect(await screen.findByText('anonymous')).toBeInTheDocument();
    expect(f.count('POST /api/auth/forward')).toBe(0);
  });

  it('falls back to anonymous when the proxy headers are rejected, and tries only once per page load', async () => {
    const f = routeFetch({
      ...base, 'POST /api/auth/refresh': unauthorized(), 'GET /api/auth/methods': methods({ forwardAuth: true }),
      'POST /api/auth/forward': unauthorized(),
    });
    renderStatus();
    expect(await screen.findByText('anonymous')).toBeInTheDocument();
    await act(async () => { screen.getByText('anonymous').click(); }); // retry re-runs the probe
    expect(await screen.findByText('anonymous')).toBeInTheDocument();
    expect(f.count('POST /api/auth/refresh')).toBe(2);
    expect(f.count('POST /api/auth/forward')).toBe(1);
  });

  it('uses the session another tab just created instead of creating another one', async () => {
    const otherTab = new BroadcastChannel('synclet-auth');
    let signedIn = false;
    const f = routeFetch({
      ...base,
      'POST /api/auth/refresh': async () => {
        if (signedIn) return json(200, AUTH); // the cookie the other tab's login has set
        signedIn = true;
        // Another tab finishes its forward-auth login while ours is still in its refresh.
        otherTab.postMessage({ type: 'login' });
        await new Promise((r) => setTimeout(r, 30));
        return unauthorized();
      },
      'GET /api/auth/methods': methods({ forwardAuth: true }),
      'POST /api/auth/forward': json(200, AUTH),
    });
    renderStatus();
    expect(await screen.findByText('authenticated')).toBeInTheDocument();
    expect(f.count('POST /api/auth/forward')).toBe(0);
    otherTab.close();
  });
});

describe('end of a session', () => {
  const base = { 'GET /api/setup/status': json(200, { needsSetup: false }), 'GET /api/auth/methods': methods() };
  const TOKEN = 'POST /api/sync/v1/items/f_a/download-token';
  let logout: () => Promise<void>;
  function Grab() { logout = authMod.useAuth().logout; return null; }

  /** Signs in and leaves traces of the user in every per-user store of the tab. */
  async function signedIn(routes: Parameters<typeof routeFetch>[0] = {}) {
    const f = routeFetch({
      ...base, 'POST /api/auth/refresh': json(200, AUTH), 'POST /api/auth/logout': new Response(null, { status: 204 }),
      [TOKEN]: json(200, { url: '/content', token: 'dt' }), ...routes,
    });
    const { qc, wrapper: Wrapper } = testQueryClient();
    render(<Wrapper><authMod.AuthProvider><Status /><Grab /></authMod.AuthProvider></Wrapper>);
    await screen.findByText('authenticated');
    const preview = await import('@/features/preview/preview-url');
    const queue = (await import('@/features/files/uploads')).getUploadQueue();
    const item = { id: 'f_a', etag: 'e' };
    await preview.previewToken(item);
    queue.addGroup('Holiday');
    qc.setQueryData(['folder', 'root'], { items: [] });
    qc.setQueryData(['auth', 'methods'], {});
    localStorage.setItem('tus::synclet|root|a.txt::1', '{}');
    localStorage.setItem('synclet.search.recent.u1', '["salary"]');
    localStorage.setItem('synclet.files.view', '"grid"'); // a preference of the browser: stays
    const left = () => ({
      preview: preview.peekPreviewToken(item) !== null, uploads: queue.groupSnapshot().length,
      folder: qc.getQueryData(['folder', 'root']) !== undefined, fingerprints: Object.keys(localStorage).filter((k) => k.startsWith('tus::')).length,
      searches: localStorage.getItem('synclet.search.recent.u1') !== null, view: localStorage.getItem('synclet.files.view') !== null,
    });
    expect(left()).toEqual({ preview: true, uploads: 1, folder: true, fingerprints: 1, searches: true, view: true });
    return { f, qc, left };
  }
  const NOTHING = { preview: false, uploads: 0, folder: false, fingerprints: 0, searches: false, view: true };
  const EVERYTHING = { preview: true, uploads: 1, folder: true, fingerprints: 1, searches: true, view: true };
  afterEach(() => { localStorage.clear(); });

  it('logout forgets everything of the user, and tells the other tabs', async () => {
    const { left, qc } = await signedIn();
    const otherTab = new BroadcastChannel('synclet-auth');
    const received: unknown[] = [];
    otherTab.onmessage = (e) => received.push(e.data);
    await act(() => logout());
    expect(screen.getByText('anonymous')).toBeInTheDocument();
    expect(left()).toEqual(NOTHING);
    expect(qc.getQueryData(['auth', 'methods'])).toBeDefined(); // the login page's own, not the user's
    await vi.waitFor(() => expect(received).toEqual([{ type: 'logout' }]));
  });

  it.each([
    ['the server answers 503', () => new Response('', { status: 503 })],
    ['the server is unreachable', () => { throw new TypeError('Failed to fetch'); }],
  ])('logout fails and keeps the session when %s', async (_name, answer) => {
    const { left } = await signedIn({ 'POST /api/auth/logout': answer });
    const otherTab = new BroadcastChannel('synclet-auth');
    const received: unknown[] = [];
    otherTab.onmessage = (e) => received.push(e.data);
    await act(async () => { await expect(logout()).rejects.toThrow(); });
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.getByText('authenticated')).toBeInTheDocument();
    expect(left()).toEqual(EVERYTHING);
    expect(received).toEqual([]);
  });

  it('logout waits for a running refresh, so it ends the session with the current cookie', async () => {
    let answer: ((r: Response) => void) | undefined;
    let first = true;
    const { f } = await signedIn({
      'POST /api/auth/refresh': () => {
        if (first) { first = false; return json(200, AUTH); }
        return new Promise<Response>((r) => { answer = r; });
      },
    });
    const { refreshSession } = await import('./api');
    const refresh = refreshSession();
    await vi.waitFor(() => expect(answer).toBeDefined());
    let done!: Promise<void>;
    act(() => { done = logout(); });
    await new Promise((r) => setTimeout(r, 20));
    expect(f.count('POST /api/auth/logout')).toBe(0);
    await act(async () => { answer!(json(200, AUTH)); await refresh; await done; });
    expect(f.count('POST /api/auth/logout')).toBe(1);
    expect(screen.getByText('anonymous')).toBeInTheDocument();
  });

  it('a logout in another tab forgets everything here too', async () => {
    const { left } = await signedIn();
    await act(async () => { new BroadcastChannel('synclet-auth').postMessage({ type: 'logout' }); });
    expect(await screen.findByText('anonymous')).toBeInTheDocument();
    expect(left()).toEqual(NOTHING);
  });

  it('an expired session forgets everything', async () => {
    let expired = false;
    const { left } = await signedIn({ 'POST /api/auth/refresh': () => (expired ? unauthorized() : json(200, AUTH)) });
    expired = true;
    const { refreshSession } = await import('./api');
    await act(async () => { await refreshSession(); });
    expect(screen.getByText('anonymous')).toBeInTheDocument();
    expect(left()).toEqual(NOTHING);
  });

  it('a token refresh keeps everything, another user signing in elsewhere does not', async () => {
    let user = AUTH.user;
    const { left } = await signedIn({ 'POST /api/auth/refresh': () => json(200, { ...AUTH, user }) });
    const { refreshSession } = await import('./api');
    await act(async () => { await refreshSession(); });
    expect(left()).toEqual(EVERYTHING);
    user = { ...AUTH.user, id: 'u2' };
    await act(async () => { await refreshSession(); });
    expect(screen.getByText('authenticated')).toBeInTheDocument();
    expect(left()).toEqual(NOTHING);
  });
});

// The 404 page and share pages are outside the provider: going there and back mounts a new one.
describe('leaving the app routes and coming back', () => {
  const user = { ...AUTH.user, displayName: 'Kim' };
  let auth: ReturnType<typeof authMod.useAuth>;
  function Grab() { auth = authMod.useAuth(); return null; }
  function mount() {
    const { wrapper: Wrapper } = testQueryClient();
    return render(<Wrapper><authMod.AuthProvider><Status /><Grab /></authMod.AuthProvider></Wrapper>);
  }
  async function remountedAs(status: string) {
    cleanup();
    mount();
    await act(async () => { await new Promise((r) => setTimeout(r, 0)); });
    expect(screen.getByRole('button')).toHaveTextContent(status);
  }

  it('keeps a user signed in who entered the password', async () => {
    routeFetch({
      'GET /api/setup/status': json(200, { needsSetup: false }), 'POST /api/auth/refresh': unauthorized(), 'GET /api/auth/methods': methods(),
      'POST /api/auth/login': json(200, { ...AUTH, user }), 'POST /api/auth/logout': new Response(null, { status: 204 }),
    });
    mount();
    await screen.findByText('anonymous');
    await act(() => auth.login('kim', 'pw'));
    await remountedAs('authenticated');
    expect(auth.user?.displayName).toBe('Kim');
    await act(() => auth.logout());
    await remountedAs('anonymous');
  });

  it('does not lead back to the setup after it was completed', async () => {
    routeFetch({ 'GET /api/setup/status': json(200, { needsSetup: true }), 'POST /api/setup': json(200, { ...AUTH, user }) });
    mount();
    await screen.findByText('needs-setup');
    await act(() => auth.completeSetup({ setupToken: 't', username: 'kim', displayName: 'Kim', password: 'pw' }));
    await remountedAs('authenticated');
    expect(auth.user?.displayName).toBe('Kim');
  });
});

describe('LoginPage', () => {
  it('redirects to /setup while setup is pending', async () => {
    routeFetch({ 'GET /api/setup/status': json(200, { needsSetup: true }), 'GET /api/auth/methods': methods() });
    const { LoginPage } = await import('@/pages/LoginPage');
    const router = createMemoryRouter(
      [{ path: '/login', element: <LoginPage /> }, { path: '/setup', element: <p>setup-route</p> }],
      { initialEntries: ['/login'] },
    );
    const { wrapper: Wrapper } = testQueryClient();
    render(<Wrapper><authMod.AuthProvider><RouterProvider router={router} /></authMod.AuthProvider></Wrapper>);
    expect(await screen.findByText('setup-route')).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/setup');
  });
});
