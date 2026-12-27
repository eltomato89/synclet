import type { SyncDevice } from '@synclet/shared';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeAll, expect, it, vi } from 'vitest';
import de from '@/locales/de.json';
import i18n from '@/lib/i18n';
import { json, routeFetch } from '@/test/fetch';
import { testQueryClient } from '@/test/query';
import { DevicesPage } from './DevicesPage';

beforeAll(async () => { await i18n.changeLanguage('en'); });
afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const device = (id: string, name: string, p: Partial<SyncDevice> = {}): SyncDevice =>
  ({ id, name, platform: 'ios', appVersion: '1.2.0', createdAt: '2026-01-01T00:00:00Z', lastSeenAt: new Date(Date.now() - 3 * 3600_000).toISOString(), ...p });

function show() {
  const q = testQueryClient();
  render(<q.wrapper><MemoryRouter><DevicesPage /></MemoryRouter></q.wrapper>);
  return q;
}

it('lists the own devices with platform, version and when they were last seen', async () => {
  routeFetch({ 'GET /api/sync/v1/devices': json(200, [device('d1', 'Kims iPhone'), device('d2', 'Laptop', { platform: 'windows', lastSeenAt: null })]) });
  show();
  const phone = await screen.findByRole('row', { name: /Kims iPhone/ });
  expect(phone).toHaveTextContent('iOS');
  expect(phone).toHaveTextContent('1.2.0');
  expect(phone).toHaveTextContent('3 hours ago');
  expect(screen.getByRole('row', { name: /Laptop/ })).toHaveTextContent('Never');
});

it('says that share links end too, and revokes the device only after the confirmation', async () => {
  let list = [device('d1', 'Kims iPhone'), device('d2', 'Laptop')];
  const { count } = routeFetch({
    'GET /api/sync/v1/devices': () => json(200, list),
    'DELETE /api/sync/v1/devices/d1': () => { list = list.slice(1); return new Response(null, { status: 204 }); },
  });
  const { invalidated } = show();
  fireEvent.click(await screen.findByRole('button', { name: 'Revoke device Kims iPhone' }));
  const dialog = await screen.findByRole('alertdialog');
  expect(dialog).toHaveTextContent('Share links created on it stop working');
  expect(count('DELETE /api/sync/v1/devices/d1')).toBe(0);
  fireEvent.click(within(dialog).getByRole('button', { name: 'Revoke device' }));
  await waitFor(() => expect(screen.queryByRole('row', { name: /Kims iPhone/ })).toBeNull());
  expect(screen.getByRole('row', { name: /Laptop/ })).toBeInTheDocument();
  expect(count('DELETE /api/sync/v1/devices/d1')).toBe(1);
  expect(invalidated()).toContainEqual(['shares']); // its links left the "Shared" page
});

it('keeps the dialog open with the reason when revoking fails', async () => {
  routeFetch({
    'GET /api/sync/v1/devices': json(200, [device('d1', 'Kims iPhone')]),
    'DELETE /api/sync/v1/devices/d1': json(503, { statusCode: 503, code: 'server_error', message: 'x' }),
  });
  show();
  fireEvent.click(await screen.findByRole('button', { name: 'Revoke device Kims iPhone' }));
  const dialog = await screen.findByRole('alertdialog');
  fireEvent.click(within(dialog).getByRole('button', { name: 'Revoke device' }));
  expect(await within(dialog).findByRole('alert')).toBeInTheDocument();
  expect(screen.getByText('Kims iPhone')).toBeInTheDocument();
});

it('has an empty state and an error state with a retry', async () => {
  let ok = false;
  routeFetch({ 'GET /api/sync/v1/devices': () => (ok ? json(200, []) : json(503, { statusCode: 503, code: 'server_error', message: 'x' })) });
  show();
  const retry = await screen.findByRole('button', { name: 'Try again' });
  ok = true;
  fireEvent.click(retry);
  expect(await screen.findByText('No connected devices.')).toBeInTheDocument();
});

it('mentions the share links in German too', () => {
  expect(de.devices.confirmBody).toContain('Freigabelinks');
});
