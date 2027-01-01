import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { MediaImage } from '../../src/Studiofed.Spa/src/components/MediaImage';
import { useAuth } from '../../src/Studiofed.Spa/src/contexts/AuthContext';
import { USER, json, renderPage, serve } from './helpers';

const URL_PATH = '/api/media/p1/i1';
const picture = () => new Response(new Blob(['x'], { type: 'image/webp' }));

describe('an image that doesn’t load', () => {
  beforeEach(() => {
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: () => 'blob:shown', revokeObjectURL: () => {} }));
  });

  it('shows its alt text, and can be tried again', async () => {
    let answer = json({}, 503);
    serve([['/media/p1/i1', () => answer]]);
    render(<MediaImage url={URL_PATH} alt="Low tide" restricted token="abc" retry />);
    expect(await screen.findByText('This image couldn’t be loaded.')).toBeTruthy();
    expect(screen.getByText('Low tide')).toBeTruthy();
    answer = picture();
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect((await screen.findByRole('img', { name: 'Low tide' })).getAttribute('src')).toBe('blob:shown');
  });

  it('isn’t tried again when it’s gone', async () => {
    serve([]);
    render(<MediaImage url={URL_PATH} alt="Low tide" restricted token="abc" retry />);
    expect(await screen.findByText('This image isn’t available any more.')).toBeTruthy();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('says to sign in when the session has ended, and checks it once for all the images', async () => {
    let ended = false;
    const calls = serve([
      ['/auth/me', () => (ended ? json({}, 401) : json(USER))],
      [/media/, () => { ended = true; return json({ code: 'unauthenticated' }, 401); }],
    ]);
    function Gallery() {
      const { token, user } = useAuth();
      return (
        <>
          <p>{token ? 'Signed in' : 'Signed out'}</p>
          {(user || !token) && ['i1', 'i2', 'i3'].map(id => <MediaImage key={id} url={`/api/media/p1/${id}`} alt={id} restricted token={token} retry />)}
        </>
      );
    }
    renderPage(<Gallery />, { signedIn: true });
    expect(await screen.findByText('Signed out')).toBeTruthy();
    expect(screen.getAllByText('Your session has ended. Sign in to see this image.')).toHaveLength(3);
    expect(screen.queryByRole('button')).toBeNull();
    expect(calls.filter(call => call.path === '/auth/me')).toHaveLength(2);
  });

  it('is asked for again after signing in again', async () => {
    let answer = json({}, 401);
    serve([['/media/p1/i1', () => answer]]);
    const { rerender } = render(<MediaImage url={URL_PATH} alt="Low tide" restricted token="old" retry />);
    await screen.findByText(/session has ended/);
    answer = picture();
    rerender(<MediaImage url={URL_PATH} alt="Low tide" restricted token="new" retry />);
    expect((await screen.findByRole('img', { name: 'Low tide' })).getAttribute('src')).toBe('blob:shown');
  });

  it('is an icon with a name in a link', () => {
    render(<MediaImage url={URL_PATH} alt="Low tide" />);
    fireEvent.error(screen.getByRole('img'));
    expect(screen.getByRole('img', { name: /^Low tide \(/ }).tagName).toBe('SPAN');
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('says nothing of an image that’s covered', () => {
    const { container } = render(<MediaImage url={URL_PATH} alt="" />);
    fireEvent.error(container.querySelector('img'));
    expect(container.querySelector('.media-failed').getAttribute('aria-hidden')).toBe('true');
  });

  it('leaves the picture already there when its moving copy fails', async () => {
    serve([[/animated/, json({}, 500)], ['/media/p1/i1', picture()]]);
    const { rerender } = render(<MediaImage url={URL_PATH} alt="Waves" restricted token="abc" retry />);
    await screen.findByRole('img', { name: 'Waves' });
    await act(async () => rerender(<MediaImage url={URL_PATH} alt="Waves" restricted token="abc" retry playing />));
    expect(screen.getByRole('img', { name: 'Waves' }).getAttribute('src')).toBe('blob:shown');
  });
});

it('tells the browser which sizes there are before the address, when a lazy image comes near', async () => {
  let near;
  vi.stubGlobal('IntersectionObserver', class {
    constructor(seen) { near = () => seen([{ isIntersecting: true }]); }
    observe() {}
    disconnect() {}
  });
  const { container } = render(<MediaImage url={URL_PATH} alt="Low tide" loading="lazy" sizes="50vw" />);
  const set = vi.spyOn(container.querySelector('img'), 'setAttribute');
  await act(async () => {
    near();
    await new Promise(resolve => { requestAnimationFrame(resolve); });
  });
  expect(screen.getByRole('img', { name: 'Low tide' }).getAttribute('src')).toContain('w=960');
  expect(set.mock.calls.map(([name]) => name.toLowerCase()).filter(name => ['sizes', 'srcset', 'src'].includes(name))).toEqual(['sizes', 'srcset', 'src']);
});
