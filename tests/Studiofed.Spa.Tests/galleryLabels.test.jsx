import { expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { GalleryWall } from '../../src/Studiofed.Spa/src/components/GalleryWall';
import { renderPage, serve } from './helpers';

const post = (id, more) => ({ id, username: 'ada', caption: `Pier ${id}`, visibility: 'Public', mediaUrl: `/api/media/${id}/1`, width: 3, height: 2, ...more });

it('names a tile with what its badges say', () => {
  // The wall places nothing until it has a width, and jsdom does no layout.
  vi.stubGlobal('ResizeObserver', class {
    constructor(resized) { this.resized = resized; }
    observe() { this.resized([{ contentRect: { width: 900 } }]); }
    disconnect() {}
  });
  serve([]);
  renderPage(<GalleryWall showVisibility posts={[post('1'), post('2', { mediaCount: 3, visibility: 'FollowersOnly' }), post('3', { username: 'ben', boostedBy: { handle: 'ada' } })]} />);
  expect(screen.getAllByRole('link').map(x => x.getAttribute('aria-label')).sort()).toEqual(['Pier 1', 'Pier 2, 3 images, Followers', 'Pier 3, boosted, by @ben']);
});
