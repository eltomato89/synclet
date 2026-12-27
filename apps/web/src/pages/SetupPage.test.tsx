import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { expect, it, vi } from 'vitest';
import { ApiError } from '@/lib/api';
import '@/lib/i18n';
import { SetupPage } from './SetupPage';

const completeSetup = vi.hoisted(() => vi.fn());
vi.mock('@/lib/auth', () => ({ useAuth: () => ({ status: 'needs-setup', completeSetup, retry: vi.fn() }) }));

it('sends the setup code and explains a wrong one', async () => {
  completeSetup.mockRejectedValue(new ApiError(403, 'forbidden', 'wrong setup token'));
  render(<MemoryRouter><SetupPage /></MemoryRouter>);
  const values = { setupToken: 'abc', username: 'jens', displayName: 'Jens', password: 'correct horse battery' };
  for (const [id, value] of Object.entries(values)) fireEvent.change(document.getElementById(id)!, { target: { value } });
  fireEvent.click(screen.getByRole('button', { name: /anlegen|create/i }));
  expect(completeSetup).toHaveBeenCalledWith(values);
  expect(await screen.findByText(/nicht richtig|isn't correct/)).toBeInTheDocument();
  expect(document.getElementById('setupToken')).toHaveAttribute('aria-invalid', 'true');
});
