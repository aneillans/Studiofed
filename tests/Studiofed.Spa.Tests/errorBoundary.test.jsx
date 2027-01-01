import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { createRoot } from 'react-dom/client';
import { App } from '../../src/Studiofed.Spa/src/App';
import { ErrorBoundary } from '../../src/Studiofed.Spa/src/components/ErrorBoundary';
import { reactErrorHandlers } from '../../src/Studiofed.Spa/src/telemetry';
import { USER, json, serve } from './helpers';

vi.mock('../../src/Studiofed.Spa/src/pages/ExplorePage', () => ({
  ExplorePage: () => { throw new Error('broken page'); },
}));

describe('a page that breaks', () => {
  afterEach(() => { document.body.innerHTML = ''; });

  it('leaves the navigation, and goes when another page is opened', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    serve([['/instance/rules', json([{ id: 1, text: 'Be kind.' }])]]);
    window.history.replaceState(null, '', '/explore');
    render(<App />);
    expect(screen.getByText('Something went wrong')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Reload' })).toBeTruthy();
    expect(screen.getAllByRole('link', { name: /Feed/ }).length).toBeGreaterThan(0);

    fireEvent.click(screen.getAllByRole('link', { name: /rules/i })[0]);
    expect(await screen.findByText('Be kind.')).toBeTruthy();
    expect(screen.queryByText('Something went wrong')).toBeNull();
  });

  it('is logged with telemetry off', async () => {
    const log = vi.spyOn(console, 'error').mockImplementation(() => {});
    const error = new Error('broken');
    const Broken = () => { throw error; };
    const root = createRoot(document.body.appendChild(document.createElement('div')), reactErrorHandlers);
    await act(async () => root.render(<ErrorBoundary><Broken /></ErrorBoundary>));
    expect(log).toHaveBeenCalledWith(error, expect.stringContaining('Broken'));
    await act(async () => root.unmount());
  });

  it('isn’t the admin overview when health has no details', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    window.localStorage.setItem('studiofed_token', 'token');
    serve([
      ['/auth/me', json({ ...USER, role: 'Admin', isStaff: true, isAdmin: true })],
      ['/health/ready', json({ status: 'Unhealthy' }, 503)],
    ]);
    window.history.replaceState(null, '', '/admin');
    render(<App />);
    expect(await screen.findByText('Unhealthy')).toBeTruthy();
    expect(screen.getByText('No details were given.')).toBeTruthy();
  });
});
