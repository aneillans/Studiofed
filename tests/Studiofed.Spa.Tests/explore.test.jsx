import { describe, expect, it } from 'vitest';
import { act, fireEvent, screen } from '@testing-library/react';
import { ExplorePage } from '../../src/Studiofed.Spa/src/pages/ExplorePage';
import { matchesSearch } from '../../src/Studiofed.Spa/src/utils/search';
import { json, renderPage, serve } from './helpers';

// A full page, so there are more to load.
const PAGE = Array.from({ length: 30 }, (_, i) => ({
  id: `p${i}`, username: 'ada', caption: i === 0 ? 'Low tide' : `Hill ${i}`, tags: ['walks'], createdUtc: `2026-01-${30 - i}`, width: 3, height: 2, mediaUrl: `/api/media/p${i}/i`,
}));

describe('explore', () => {
  it('filters what’s loaded, and doesn’t load on its own meanwhile', async () => {
    const calls = serve([['/images?limit=30', json(PAGE)], [/before/, json([])]]);
    const pages = () => calls.filter(c => c.path === '/images').length;
    renderPage(<ExplorePage />);
    const box = screen.getByLabelText(/Filter loaded photos/);
    // Typed before the list arrives: with no IntersectionObserver here, an unpaused list loads the next page at once.
    fireEvent.change(box, { target: { value: 'nothing like it' } });
    expect(await screen.findByText('No matches in the photos loaded so far.')).toBeTruthy();
    expect(pages()).toBe(1);
    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
    await act(async () => {});
    expect(pages()).toBe(2);
  });

  it('doesn’t give the loaded posts as the tag’s count', async () => {
    serve([['/images?tag=walks&limit=30', json(PAGE.slice(0, 2))]]);
    renderPage(<ExplorePage />, { at: '/explore?tag=walks' });
    expect(await screen.findByText('All images')).toBeTruthy();
    expect(screen.queryByText(/\d+ images?/)).toBeNull();
  });

  it('can try again after a failure', async () => {
    let answer = json({}, 500);
    serve([['/images', () => answer]]);
    renderPage(<ExplorePage />);
    await screen.findByText(/The photos couldn’t be loaded/);
    answer = json([]);
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByText(/Nothing to explore yet/)).toBeTruthy();
  });

  it('doesn’t match a caption behind a content warning', () => {
    const post = { caption: 'The ending of the film', contentWarning: 'Spoilers', username: 'ada' };
    expect(matchesSearch(post, 'ending')).toBe(false);
    expect(matchesSearch(post, 'spoilers')).toBe(true);
    expect(matchesSearch(post, 'ending', { expandWarnings: true })).toBe(true);
  });
});
