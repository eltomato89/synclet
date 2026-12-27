import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { afterEach, beforeAll, beforeEach, expect, it, vi } from 'vitest';
import { Providers } from '@/app/providers';
import { routes } from '@/app/router';
import { getUploadQueue, resetUploads } from '@/features/files/uploads';
import { resetSessionProbe } from '@/lib/auth';
import i18n from '@/lib/i18n';
import { AUTH, json, methods, routeFetch } from '@/test/fetch';

/** Uploads that stay in flight; `aborted` lists the abort(terminate) calls. */
const tus = vi.hoisted(() => ({ started: 0, aborted: [] as unknown[] }));
vi.mock('tus-js-client', () => ({
  isSupported: true,
  Upload: class {
    url = null;
    start() { tus.started++; }
    abort(terminate: boolean) { tus.aborted.push(terminate); return Promise.resolve(); }
    findPreviousUploads() { return Promise.resolve([]); }
    resumeFromPreviousUpload() {}
  },
}));

beforeAll(async () => {
  globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as never;
  await i18n.changeLanguage('en');
});
beforeEach(() => {
  tus.started = 0;
  tus.aborted = [];
  routeFetch({
    'GET /api/setup/status': json(200, { needsSetup: false }), 'GET /api/auth/methods': methods(),
    'POST /api/auth/refresh': json(200, AUTH), 'POST /api/auth/logout': new Response(null, { status: 204 }),
    'GET /api/sync/v1/account': json(200, { usedBytes: 0, quotaBytes: 0, maxUploadBytes: 10, canWrite: true, spaces: [] }),
    'GET /api/trash': json(200, []), 'GET /api/sync/v1/operations': json(200, []),
  });
});
afterEach(() => { cleanup(); resetUploads(); resetSessionProbe(); vi.restoreAllMocks(); });

async function openTrash() {
  const router = createMemoryRouter(routes, { initialEntries: ['/trash'] });
  render(<Providers><RouterProvider router={router} /></Providers>);
  await screen.findByRole('button', { name: /Jens K/ });
  return router;
}
const leave = () => { const e = new Event('beforeunload', { cancelable: true }); window.dispatchEvent(e); return e.defaultPrevented; };

it('shows running uploads and warns before leaving on every page', async () => {
  await openTrash();
  expect(leave()).toBe(false);
  act(() => getUploadQueue().enqueue([new File(['x'], 'a.txt')], 'root'));
  expect(await screen.findByRole('region', { name: 'Uploads' })).toBeInTheDocument();
  expect(leave()).toBe(true);
});

it('knows the server limit for uploads on every page', async () => {
  await openTrash();
  await screen.findByText(/used/); // the account is loaded
  act(() => getUploadQueue().enqueue([new File(['x'.repeat(11)], 'big.txt')], 'root'));
  expect(getUploadQueue().snapshot()[0]).toMatchObject({ status: 'error', error: 'too_large' });
});

it('signing out aborts the uploads and empties the queue', async () => {
  const router = await openTrash();
  act(() => getUploadQueue().enqueue([new File(['x'], 'a.txt')], 'root'));
  await waitFor(() => expect(tus.started).toBe(1));
  fireEvent.keyDown(screen.getByRole('button', { name: /Jens K/ }), { key: 'Enter' });
  fireEvent.click(await screen.findByRole('menuitem', { name: 'Sign out' }));
  await waitFor(() => expect(router.state.location.pathname).toBe('/login'));
  expect(tus.aborted).toEqual([true]);
  expect(getUploadQueue().snapshot()).toEqual([]);
  expect(screen.queryByRole('region', { name: 'Uploads' })).toBeNull();
  expect(leave()).toBe(false);
});
