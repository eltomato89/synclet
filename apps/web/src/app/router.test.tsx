import { cleanup, render, screen } from '@testing-library/react';
import { lazy, Suspense } from 'react';
import { createMemoryRouter, MemoryRouter, Route, RouterProvider, Routes, useLocation } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import i18n from '@/lib/i18n';
import { RequireAuth, routes } from './router';

const auth = vi.hoisted(() => ({ status: 'anonymous' }));
vi.mock('@/lib/auth', async (original) => ({ ...(await original<object>()), useAuth: () => auth }));

afterEach(cleanup);

const Where = () => { const l = useLocation(); return <p>{l.pathname + l.search}</p>; };
const show = (status: string) => {
  auth.status = status;
  render(
    <MemoryRouter initialEntries={['/files/d_1?x=1']}>
      <Routes>
        <Route element={<RequireAuth />}><Route path="/files/:id" element={<p>secret</p>} /></Route>
        <Route path="*" element={<Where />} />
      </Routes>
    </MemoryRouter>,
  );
};

it('sends anonymous visitors to the login page with a way back', () => {
  show('anonymous');
  expect(screen.queryByText('secret')).toBeNull();
  expect(screen.getByText('/login?next=%2Ffiles%2Fd_1%3Fx%3D1')).toBeInTheDocument();
});

it('shows the page only when signed in', () => {
  show('needs-setup');
  expect(screen.queryByText('secret')).toBeNull();
  show('authenticated');
  expect(screen.getByText('secret')).toBeInTheDocument();
});

it('a page that crashes shows an error with a way to reload, not a blank app', async () => {
  await i18n.changeLanguage('en');
  vi.spyOn(console, 'error').mockImplementation(() => {});
  const Broken = () => { throw new Error('boom'); };
  // The app's own root route with a page that throws while rendering.
  const root = { ...routes[0], children: [{ path: '/broken', element: <Broken /> }] };
  render(<RouterProvider router={createMemoryRouter([root as never], { initialEntries: ['/broken'] })} />);
  expect(await screen.findByRole('heading', { name: 'Something went wrong' })).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Reload' })).toBeInTheDocument();
  expect(screen.queryByText(/boom/)).toBeNull();
});

it.each([
  'Failed to fetch dynamically imported module: https://cloud.example.com/assets/DeleteDialog-1.js', // Chrome
  'error loading dynamically imported module: https://cloud.example.com/assets/DeleteDialog-1.js', // Firefox
  'Importing a module script failed.', // Safari
])('explains that the tab is older than the server: %s', async (message) => {
  await i18n.changeLanguage('en');
  vi.spyOn(console, 'error').mockImplementation(() => {});
  const Stale = lazy(() => Promise.reject(new TypeError(message)));
  const root = { ...routes[0], children: [{ path: '/stale', element: <Suspense><Stale /></Suspense> }] };
  render(<RouterProvider router={createMemoryRouter([root as never], { initialEntries: ['/stale'] })} />);
  expect(await screen.findByRole('heading', { name: 'Reload Synclet' })).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Reload' })).toBeInTheDocument();
});
