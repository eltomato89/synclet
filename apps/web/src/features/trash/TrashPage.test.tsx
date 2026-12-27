import type { TrashEntryWire } from '@synclet/shared';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeAll, expect, it, vi } from 'vitest';
import { Topbar, TopbarProvider } from '@/components/app-shell/Topbar';
import { TooltipProvider } from '@/components/ui/tooltip';
import * as apiMod from '@/lib/api';
import i18n from '@/lib/i18n';
import { testQueryClient } from '@/test/query';
import { EXT, SPACES, TEAM } from '@/test/spaces';
import { TrashPage } from './TrashPage';

vi.mock('@/lib/auth', () => ({ useAuth: () => ({ user: null, logout: async () => {} }) }));

beforeAll(async () => {
  globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as never;
  await i18n.changeLanguage('en');
});
afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const entry = (id: string, name: string, originalPath: string, spaceId?: string): TrashEntryWire => ({
  id, itemId: `f_${id}`, type: 'file', name, originalPath, size: 1, deletedAt: '2026-10-15T10:00:00Z', expiresAt: null, itemCount: 1,
  ...(spaceId ? { spaceId } : {}),
});

function renderWith(entries: TrashEntryWire[]) {
  vi.spyOn(apiMod, 'api').mockImplementation(async (path: string, init?: { method?: string }) => {
    if (init?.method === 'DELETE') return { removed: 1 };
    if (path === '/sync/v1/account') return { spaces: SPACES };
    if (path === '/trash') return entries;
    throw new apiMod.ApiError(404, 'not_found', 'x');
  });
  const { wrapper: W } = testQueryClient();
  render(<W><MemoryRouter><TooltipProvider><TopbarProvider><Topbar onOpenNavigation={() => {}} /><TrashPage /></TopbarProvider></TooltipProvider></MemoryRouter></W>);
}

it('shows the space as the start of the original location', async () => {
  renderWith([entry('1', 'mine.txt', 'Docs/mine.txt'), entry('2', 'ours.txt', 'Belege/ours.txt', TEAM)]);
  const ours = (await screen.findAllByText('ours.txt'))[0].closest('tr')!;
  expect(await within(ours).findAllByText('Familie / Belege')).not.toHaveLength(0);
  const mine = screen.getAllByText('mine.txt')[0].closest('tr')!;
  expect(within(mine).getAllByText('My files / Docs')).not.toHaveLength(0);
});

const emptied = () => vi.mocked(apiMod.api).mock.calls.filter(([, init]) => init?.method === 'DELETE').map(([path]) => path);

it('"Empty trash" with only personal entries asks right away and empties "My files"', async () => {
  renderWith([entry('1', 'mine.txt', 'mine.txt', 'personal')]);
  await screen.findAllByText('mine.txt');
  fireEvent.click(await screen.findByRole('button', { name: 'Empty trash' }));
  const dialog = await screen.findByRole('alertdialog', { name: 'Empty the trash?' });
  expect(within(dialog).getByText(/1 item is deleted for good/)).toBeInTheDocument();
  fireEvent.click(within(dialog).getByRole('button', { name: 'Empty trash' }));
  await waitFor(() => expect(emptied()).toEqual(['/trash']));
});

it('with entries in several spaces, "Empty trash" asks which one and empties only that', async () => {
  renderWith([entry('1', 'mine.txt', 'mine.txt'), entry('2', 'ours.txt', 'ours.txt', TEAM), entry('3', 'more.txt', 'more.txt', TEAM), entry('4', 'nas.txt', 'nas.txt', EXT)]);
  await screen.findAllByText('ours.txt');
  fireEvent.keyDown(await screen.findByRole('button', { name: 'Empty trash' }), { key: 'Enter' });
  // NAS is read-only: its trash cannot be emptied.
  expect((await screen.findAllByRole('menuitem')).map((x) => x.textContent)).toEqual(['My files1', 'Familie2']);
  fireEvent.click(screen.getByRole('menuitem', { name: /Familie/ }));
  const dialog = await screen.findByRole('alertdialog', { name: 'Empty the trash of “Familie”?' });
  expect(within(dialog).getByText(/All 2 items are deleted for good/)).toBeInTheDocument();
  fireEvent.click(within(dialog).getByRole('button', { name: 'Empty trash' }));
  await waitFor(() => expect(emptied()).toEqual([`/trash?space=${TEAM}`]));
});

it('offers no "Empty trash" when only read-only spaces have deleted items', async () => {
  renderWith([entry('2', 'nas.txt', 'nas.txt', EXT)]);
  expect(await screen.findAllByText('NAS')).not.toHaveLength(0);
  expect(screen.queryByRole('button', { name: 'Empty trash' })).toBeNull();
});
