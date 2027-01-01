import { describe, expect, it } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { FormMessage } from '../../src/Studiofed.Spa/src/components/FormMessage';
import { PasswordChange } from '../../src/Studiofed.Spa/src/components/PasswordChange';
import { AuthPage } from '../../src/Studiofed.Spa/src/pages/AuthPage';
import { AdminPage } from '../../src/Studiofed.Spa/src/pages/AdminPage';
import { USER, held, json, renderPage, serve } from './helpers';

describe('form messages', () => {
  it('go into a region that was already in the page', () => {
    const { rerender } = render(<FormMessage error="" notice="" />);
    const alert = screen.getByRole('alert');
    const status = screen.getByRole('status');
    expect(alert.childNodes).toHaveLength(0);
    rerender(<FormMessage error="No" notice="" />);
    expect(screen.getByRole('alert')).toBe(alert);
    expect(alert.textContent).toBe('No');
    rerender(<FormMessage error="" notice="Saved" />);
    expect(alert.childNodes).toHaveLength(0);
    expect(status.textContent).toBe('Saved');
  });

  it('announce a failed sign-in, and again when it fails again', async () => {
    const answers = [held(), held()];
    let n = 0;
    serve([['POST /auth/login', () => answers[n++].promise]]);
    renderPage(<AuthPage />, { at: '/auth' });
    await act(async () => {});
    const alert = screen.getAllByRole('alert')[0];
    expect(alert.textContent).toBe('');
    fireEvent.change(screen.getByLabelText('Username or email'), { target: { value: 'ada' } });
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'nope' } });
    for (const answer of answers) {
      await act(async () => { fireEvent.submit(screen.getByLabelText('Password').closest('form')); });
      expect(alert.textContent).toBe('');
      await answer.send(json({ error: 'Wrong password.' }, 401));
      expect(alert.textContent).toBe('Wrong password.');
    }
  });

  it('point a field at what’s wrong with it', async () => {
    serve([['/auth/me', json(USER)]]);
    renderPage(<PasswordChange />, { signedIn: true });
    await act(async () => {});
    fireEvent.change(screen.getByLabelText('New password'), { target: { value: 'one' } });
    fireEvent.change(screen.getByLabelText('New password again'), { target: { value: 'two' } });
    fireEvent.submit(screen.getByLabelText('New password').closest('form'));
    const again = screen.getByLabelText('New password again');
    expect(again.getAttribute('aria-invalid')).toBe('true');
    expect(document.getElementById(again.getAttribute('aria-describedby')).textContent).toBe('The new passwords don’t match.');
  });

  it('don’t announce that an automatic refresh failed', async () => {
    let up = true;
    serve([
      ['/auth/me', json({ ...USER, role: 'Admin', isStaff: true, isAdmin: true })],
      ['/ops/federation/destinations', () => (up ? json([]) : json({ error: 'Down for a moment.' }, 500))],
    ]);
    renderPage(<AdminPage />, { at: '/admin?tab=federation', signedIn: true });
    await act(async () => {});
    up = false;
    await act(async () => { fireEvent.click(screen.getAllByRole('button', { name: 'Refresh' })[0]); });
    const shown = await screen.findByText('Down for a moment.');
    expect(shown.closest('[role]')?.getAttribute('role')).not.toBe('alert');
  });
});
