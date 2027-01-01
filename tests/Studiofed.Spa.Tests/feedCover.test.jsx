import { expect, it, vi } from 'vitest';
import { fireEvent, screen } from '@testing-library/react';
import { FeedPage } from '../../src/Studiofed.Spa/src/pages/FeedPage';
import { json, renderPage, serve } from './helpers';

it('puts a sensitive image’s Show button beside the link to the post, and moves on to the link', async () => {
  const errors = vi.spyOn(console, 'error');
  serve([['/images', json([{ id: 'p1', username: 'ada', caption: 'Dusk', visibility: 'Public', sensitive: true, mediaUrl: '/api/media/p1' }])], ['/tags/trending', json([])]]);
  renderPage(<FeedPage />);
  const show = await screen.findByRole('button', { name: /Sensitive content/ });
  const link = screen.getByRole('link', { name: 'Open image by @ada' });
  expect(show.closest('a')).toBeNull();
  expect(document.querySelectorAll('.sensitive__cover')).toHaveLength(1);
  expect(link.querySelector('a, button')).toBeNull();

  fireEvent.click(show);
  expect(screen.queryByRole('button', { name: /Sensitive content/ })).toBeNull();
  expect(document.activeElement).toBe(link);
  expect(errors.mock.calls.filter(([x]) => String(x).includes('descendant'))).toEqual([]);
});
