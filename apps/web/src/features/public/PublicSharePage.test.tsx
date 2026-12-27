import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Providers } from '@/app/providers';
import { routes } from '@/app/router';
import i18n from '@/lib/i18n';

const TOKEN = 'lR9zzMewDYRVy0tlYwQ9158nOL8ut4E2BT4gU41Nyrg';
const BASE = `/api/public/shares/${TOKEN}`;
const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });

const folderInfo = {
  id: 'd_root', name: 'Urlaub 2026', type: 'folder', size: 4096, mime: null, ownerDisplayName: 'Jens Köhler',
  allowDownload: true, allowUpload: true, expiresAt: null,
};
const entries = [
  { id: 'd_1', name: 'Fotos', type: 'folder', size: 0, mime: null, modifiedAt: '2026-10-01T10:00:00Z', hasThumbnail: false },
  { id: 'f_1', name: 'Strand.png', type: 'file', size: 2048, mime: 'image/png', modifiedAt: '2026-10-01T10:00:00Z', hasThumbnail: true },
];

/** Routes fetch calls by URL; records every URL requested. */
function mockServer(handler: (url: string, init?: RequestInit) => Response | undefined) {
  const urls: string[] = [];
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url;
    urls.push(url);
    return handler(url, init) ?? json(500, { code: 'unexpected', message: url });
  });
  return urls;
}

function renderAt(path: string) {
  const router = createMemoryRouter(routes, { initialEntries: [path] });
  render(<Providers><RouterProvider router={router} /></Providers>);
  return router;
}

const noSessionCalls = (urls: string[]) => {
  expect(urls.length).toBeGreaterThan(0);
  for (const u of urls) {
    expect(u).not.toMatch(/^\/api\/(auth|setup)/);
    expect(u.startsWith(`${BASE}`)).toBe(true);
  }
};

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  document.head.querySelectorAll('meta[name="robots"], meta[name="referrer"]').forEach((m) => m.remove());
});

describe('PublicSharePage', () => {
  it('unlocks a password share and lists the folder without any auth request', async () => {
    let unlocked = false;
    const urls = mockServer((url, init) => {
      if (url === `${BASE}/unlock`) {
        const { password } = JSON.parse(String(init?.body)) as { password: string };
        if (password !== 'geheim123') return json(401, { code: 'unauthorized' });
        unlocked = true;
        return new Response(null, { status: 204 });
      }
      if (!unlocked) return json(401, { code: 'share_password_required' });
      if (url === BASE) return json(200, folderInfo);
      if (url === `${BASE}/items`) return json(200, entries);
      return undefined;
    });
    renderAt(`/s/${TOKEN}`);

    const field = await screen.findByLabelText('Password');
    expect(screen.getByRole('heading', { name: 'This link is password protected' })).toBeInTheDocument();
    fireEvent.change(field, { target: { value: 'wrong' } });
    await act(async () => { fireEvent.submit(field.closest('form')!); });
    expect(await screen.findByText("That password isn't right.")).toBeInTheDocument();

    fireEvent.change(field, { target: { value: 'geheim123' } });
    await act(async () => { fireEvent.submit(field.closest('form')!); });

    expect(await screen.findByRole('heading', { name: 'Urlaub 2026' })).toBeInTheDocument();
    expect(screen.getByText('Jens Köhler')).toBeInTheDocument();
    const list = await screen.findByRole('list', { name: 'Contents' });
    expect(within(list).getByText('Fotos')).toBeInTheDocument();
    expect(within(list).getByText('Strand.png')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /Download all as ZIP/ })).toHaveAttribute('href', `${BASE}/zip`);
    expect(screen.getByRole('button', { name: 'Choose files' })).toBeInTheDocument();
    expect(document.head.querySelector('meta[name="robots"]')).toHaveAttribute('content', 'noindex, nofollow');

    noSessionCalls(urls);
  });

  it('renders the owner name literally, never as markup', async () => {
    mockServer((url) => (url === BASE ? json(200, { ...folderInfo, ownerDisplayName: '<b>x</b> <img src=x onerror=alert(1)>' }) : url === `${BASE}/items` ? json(200, []) : undefined));
    renderAt(`/s/${TOKEN}`);
    const owner = await screen.findByText('<b>x</b> <img src=x onerror=alert(1)>');
    expect(owner.tagName).toBe('STRONG');
    expect(owner.parentElement).toHaveTextContent('<b>x</b> <img src=x onerror=alert(1)> shared a folder with you');
    expect(document.querySelector('img[src="x"]')).toBeNull();
    expect(owner.querySelector('b')).toBeNull();
  });

  it('shows the not-found state for unknown or revoked links', async () => {
    const urls = mockServer(() => json(404, { code: 'not_found' }));
    renderAt(`/s/${TOKEN}`);
    expect(await screen.findByRole('heading', { name: "This link doesn't work" })).toBeInTheDocument();
    noSessionCalls(urls);
  });

  it('shows the expired state on 410', async () => {
    mockServer(() => json(410, { code: 'share_expired' }));
    renderAt(`/s/${TOKEN}`);
    expect(await screen.findByRole('heading', { name: 'This link has expired' })).toBeInTheDocument();
  });

  it('shows a file share without download button when downloads are off, and never renders SVG content inline', async () => {
    const urls = mockServer((url) => (url === BASE
      ? json(200, { ...folderInfo, id: 'f_svg', name: 'logo.svg', type: 'file', mime: 'image/svg+xml', allowDownload: false, allowUpload: false })
      : undefined));
    renderAt(`/s/${TOKEN}`);
    expect(await screen.findByRole('heading', { name: 'logo.svg' })).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /Download/ })).toBeNull();
    expect(screen.getByText('View only')).toBeInTheDocument();
    const img = screen.getByRole('img', { name: 'Preview of logo.svg' });
    expect(img).toHaveAttribute('src', `${BASE}/items/f_svg/thumbnail?size=1024`);
    await act(async () => { fireEvent.error(img); });
    // No thumbnail: fall back to the no-preview panel, never to the SVG itself.
    expect(screen.queryByRole('img', { name: 'Preview of logo.svg' })).toBeNull();
    expect(document.querySelector(`img[src*="/content"]`)).toBeNull();
    expect(screen.getByText(/the owner has turned off downloads/)).toBeInTheDocument();
    noSessionCalls(urls);
  });

  const viewOnly = (name: string, mime: string) => ({ ...folderInfo, id: 'f_t', name, type: 'file', mime, size: 20, allowDownload: false, allowUpload: false });
  const showFile = (name: string, mime: string, content: Response) => {
    const urls = mockServer((url) => (url === BASE ? json(200, viewOnly(name, mime)) : url === `${BASE}/items/f_t/content` ? content : undefined));
    renderAt(`/s/${TOKEN}`);
    return urls;
  };

  it('shows the text of a view-only text file, never as markup', async () => {
    const urls = showFile('notes.txt', 'text/plain', new Response('Hello <img src=x onerror=alert(1)>'));
    expect(await screen.findByText('Hello <img src=x onerror=alert(1)>')).toBeInTheDocument();
    expect(document.querySelector('img[src="x"]')).toBeNull();
    expect(screen.queryByText(/There's no preview/)).toBeNull();
    noSessionCalls(urls);
  });

  it('renders a view-only markdown file sanitized', async () => {
    showFile('README.md', 'text/markdown', new Response('# Trip\n\n<script>window.pwned = 1</script><img src=x onerror="alert(1)">\n\n[x](javascript:alert(1))'));
    expect(await screen.findByRole('heading', { name: 'Trip' })).toBeInTheDocument();
    const article = document.querySelector('article')!;
    expect(article.querySelector('script, img, [onerror], [href]')).toBeNull();
    expect(article.textContent).not.toContain('pwned');
  });

  it('highlights a view-only code file', async () => {
    showFile('app.js', 'text/javascript', new Response('const x = "<b>";'));
    await vi.waitFor(() => expect(document.querySelector('.hljs-keyword')?.textContent).toBe('const'));
    expect(document.querySelector('code b')).toBeNull();
  });

  it('falls back to the no-preview panel when the server refuses the content', async () => {
    showFile('data.json', 'application/json', json(403, { code: 'forbidden' }));
    expect(await screen.findByText(/There's no preview/)).toBeInTheDocument();
  });

  it('loads the other share when the token in the address changes', async () => {
    mockServer((url) => (url === BASE ? json(200, folderInfo)
      : url === '/api/public/shares/other' ? json(200, { ...folderInfo, id: 'd_2', name: 'Rechnungen' })
        : url.endsWith('/items') ? json(200, []) : undefined));
    const router = renderAt(`/s/${TOKEN}`);
    expect(await screen.findByRole('heading', { name: 'Urlaub 2026' })).toBeInTheDocument();
    await act(async () => { await router.navigate('/s/other'); });
    expect(await screen.findByRole('heading', { name: 'Rechnungen' })).toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Urlaub 2026' })).toBeNull();
  });

  it('frames a PDF without passing the address of the share on', async () => {
    showFile('plan.pdf', 'application/pdf', new Response(''));
    expect(await screen.findByTitle('plan.pdf')).toHaveAttribute('referrerpolicy', 'no-referrer');
  });

  it.each([[true, 1], [false, 0]])('offers the whole file below a text that is cut off, if downloads are allowed (%s)', async (allowDownload, buttons) => {
    mockServer((url) => (url === BASE ? json(200, { ...viewOnly('big.txt', 'text/plain'), size: 5_000_000, allowDownload })
      : url.startsWith(`${BASE}/items/f_t/content`) ? new Response('start of it', { status: 206, headers: { 'content-range': 'bytes 0-10/5000000' } }) : undefined));
    renderAt(`/s/${TOKEN}`);
    const note = (await screen.findByText(i18n.t('preview.truncated'))).parentElement!;
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
    expect(within(note).queryAllByRole('button')).toHaveLength(buttons);
    if (!buttons) return;
    fireEvent.click(within(note).getByRole('button'));
    await vi.waitFor(() => expect(click).toHaveBeenCalled());
    expect((click.mock.contexts[0] as HTMLAnchorElement).getAttribute('href')).toBe(`${BASE}/items/f_t/content?download=1`);
  });

  it('leaves the session alone when the user signs in in another tab', async () => {
    const urls = mockServer((url) => (url === BASE ? json(200, folderInfo) : url.endsWith('/items') ? json(200, []) : undefined));
    renderAt(`/s/${TOKEN}`);
    await screen.findByRole('heading', { name: 'Urlaub 2026' });
    const otherTab = new BroadcastChannel('synclet-auth');
    otherTab.postMessage({ type: 'login' });
    await act(async () => { await new Promise((r) => setTimeout(r, 50)); });
    otherTab.close();
    noSessionCalls(urls);
  });
});
