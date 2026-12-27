import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeAll, expect, it, vi } from 'vitest';
import * as apiMod from '@/lib/api';
import i18n from '@/lib/i18n';
import { FakeUpload, httpError, item, itemResponse, TUS } from '@/test/tus';
import { UploadPanel } from './UploadPanel';
import { UploadQueue } from './uploads';

const flush = () => act(async () => { await new Promise((r) => setTimeout(r, 0)); });

beforeAll(async () => { await i18n.changeLanguage('en'); });
afterEach(cleanup);

it('shows a folder upload as one row with its file count and folder errors', async () => {
  FakeUpload.instances = [];
  const q = new UploadQueue(() => 'tok', () => {}, undefined, TUS);
  const g = q.addGroup('Urlaub');
  render(<UploadPanel queue={q} />);
  expect(screen.getByText('Folder “Urlaub”: 0 of 0 files')).toBeInTheDocument();
  expect(screen.getAllByText('Creating folders …').length).toBeGreaterThan(0);

  act(() => {
    q.updateGroup(g, { name: 'Urlaub (2)' });
    q.enqueue([new File(['x'], 'a.jpg'), new File(['y'], 'b.jpg')], 'd_1', g);
    q.updateGroup(g, { state: 'ready', errors: [{ path: 'Urlaub/Bilder', code: 'invalid_name', files: 3 }] });
  });
  FakeUpload.instances[0].options.onSuccess!({ lastResponse: itemResponse(item('f_1', 'a.jpg')) });
  await flush();
  expect(screen.getByText('Folder “Urlaub (2)”: 1 of 2 files')).toBeInTheDocument();
  expect(screen.getByText(/1 folder could not be created/)).toBeInTheDocument();
  expect(screen.getByText(/“Urlaub\/Bilder”:/)).toBeInTheDocument();
  // Grouped files are not listed one by one.
  expect(screen.queryByText('b.jpg')).toBeNull();

  fireEvent.click(screen.getByRole('button', { name: 'Cancel folder upload' }));
  expect(q.groupSnapshot()).toEqual([]);
  expect(q.snapshot()).toEqual([]);
});

it('retries an upload that failed as unauthorized even when the session refresh fails', async () => {
  FakeUpload.instances = [];
  const refresh = vi.spyOn(apiMod, 'refreshSession').mockRejectedValue(new apiMod.ApiError(0, 'network', 'offline'));
  const q = new UploadQueue(() => 'tok', () => {}, undefined, TUS);
  render(<UploadPanel queue={q} />);
  act(() => q.enqueue([new File(['x'], 'a.jpg')], 'd_1'));
  FakeUpload.instances[0].options.onError!(httpError(401));
  await flush();
  expect(q.snapshot()[0]).toMatchObject({ status: 'error', error: 'unauthorized' });
  await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Try again' })); });
  expect(refresh).toHaveBeenCalled();
  expect(FakeUpload.instances).toHaveLength(2);
  expect(q.snapshot()[0].status).toBe('uploading');
});
