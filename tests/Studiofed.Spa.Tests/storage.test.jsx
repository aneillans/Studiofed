import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { App } from '../../src/Studiofed.Spa/src/App';
import { getStored, removeStored, setStored } from '../../src/Studiofed.Spa/src/storage';
import { USER, json, serve } from './helpers';

const blocked = () => { throw new DOMException('Access is denied for this document.', 'SecurityError'); };

describe('storage', () => {
  it('saves in the browser', () => {
    setStored('a', '1');
    expect(window.localStorage.getItem('a')).toBe('1');
    expect(getStored('a')).toBe('1');
    removeStored('a');
    expect(getStored('a')).toBeNull();
  });

  it('keeps what doesn’t fit in memory, until there’s room', () => {
    setStored('a', 'old');
    const full = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('', 'QuotaExceededError'); });
    setStored('a', 'new');
    expect(getStored('a')).toBe('new');
    full.mockRestore();
    setStored('a', 'newer');
    expect(getStored('a')).toBe('newer');
    expect(window.localStorage.getItem('a')).toBe('newer');
  });
});

describe('with storage blocked', () => {
  beforeEach(() => { vi.spyOn(window, 'localStorage', 'get').mockImplementation(blocked); });

  it('shows a public page', async () => {
    window.history.replaceState(null, '', '/rules');
    serve([['/instance/rules', json([{ id: 1, text: 'Be kind.' }])]]);
    render(<App />);
    expect(await screen.findByText('Be kind.')).toBeTruthy();
  });

  it('signs in, for as long as the page is open', async () => {
    window.history.replaceState(null, '', '/auth');
    const calls = serve([
      ['POST /auth/login', json({ token: 'fresh', user: USER })],
      ['/auth/me', json(USER)],
      [/^GET \/(feed|images)/, json([])],
    ]);
    render(<App />);
    fireEvent.change(await screen.findByLabelText(/username or email/i), { target: { value: 'ada' } });
    fireEvent.change(screen.getByLabelText(/^password/i), { target: { value: 'secret' } });
    fireEvent.submit(screen.getByLabelText(/^password/i).closest('form'));
    await vi.waitFor(() => expect(calls.some(c => c.path === '/auth/me')).toBe(true));
    expect(getStored('studiofed_token')).toBe('fresh');
    removeStored('studiofed_token');
  });
});
