import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { MediaImage } from '../../src/Studiofed.Spa/src/components/MediaImage';
import { json, serve } from './helpers';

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
