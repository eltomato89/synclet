import { render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import { expect, it, vi } from 'vitest';
import { RequireAuth } from './router';

const auth = vi.hoisted(() => ({ status: 'anonymous' }));
vi.mock('@/lib/auth', async (original) => ({ ...(await original<object>()), useAuth: () => auth }));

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
