import { describe, expect, it } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import { usePagedPosts } from '../../src/Studiofed.Spa/src/hooks/usePagedPosts';
import { AuthProvider } from '../../src/Studiofed.Spa/src/contexts/AuthContext';
import { held, json, serve } from './helpers';

const posts = (name, from, to) => Array.from({ length: to - from + 1 }, (_, i) => ({ id: `${name}${from + i}`, createdUtc: `2026-01-${30 - from - i}` }));
const ids = result => result.current.items.map(p => p.id);

function paged(url, options) {
  return renderHook(({ url, ...rest }) => usePagedPosts(url, { pageSize: 2, ...rest }), { wrapper: AuthProvider, initialProps: { url, ...options } });
}

describe('usePagedPosts', () => {
  it('clears one list as soon as another is asked for', async () => {
    const birds = held();
    serve([['/images?tag=cats&limit=2', json(posts('cat', 1, 2))], ['/images?tag=birds&limit=2', birds.promise]]);
    const { result, rerender } = paged('/images?tag=cats');
    await waitFor(() => expect(ids(result)).toEqual(['cat1', 'cat2']));

    rerender({ url: '/images?tag=birds' });
    expect(ids(result)).toEqual([]);
    expect(result.current.loading).toBe(true);
    await birds.send(json(posts('bird', 1, 1)));
    expect(ids(result)).toEqual(['bird1']);
  });

  it('drops a page that arrives after the list has changed', async () => {
    const late = held();
    const calls = serve([
      ['/images?tag=cats&limit=2', json(posts('cat', 1, 2))],
      [/tag=cats.*before/, late.promise],
      ['/images?tag=birds&limit=2', json(posts('bird', 1, 2))],
      [/tag=birds.*before/, json(posts('bird', 3, 3))],
    ]);
    const { result, rerender } = paged('/images?tag=cats');
    await waitFor(() => expect(result.current.hasMore).toBe(true));
    act(() => { result.current.loadMore(); });

    rerender({ url: '/images?tag=birds' });
    expect(calls.find(c => c.full.includes('before')).signal.aborted).toBe(true);
    await waitFor(() => expect(ids(result)).toEqual(['bird1', 'bird2']));
    // The new list can load more while the old one's page is still on its way.
    await act(() => result.current.loadMore());
    await late.send(json(posts('cat', 3, 4)));
    expect(ids(result)).toEqual(['bird1', 'bird2', 'bird3']);
    expect(result.current.loadingMore).toBe(false);
  });

  it('keeps what’s shown while the same list reloads, and if that fails', async () => {
    const again = held();
    let asked = 0;
    serve([['/feed', () => (asked++ ? again.promise : json(posts('a', 1, 2)))]]);
    const { result, rerender } = paged('/feed', { reloadKey: 1 });
    await waitFor(() => expect(ids(result)).toEqual(['a1', 'a2']));
    rerender({ url: '/feed', reloadKey: 2 });
    expect(result.current.loading).toBe(true);
    expect(ids(result)).toEqual(['a1', 'a2']);
    await again.send(json({}, 500));
    expect(result.current.error.status).toBe(500);
    expect(ids(result)).toEqual(['a1', 'a2']);
  });

  it('follows the server’s next page, even after a short one', async () => {
    const calls = serve([
      ['/feed?limit=2', json(posts('a', 1, 1), 200, { Link: '</api/feed?limit=2&before=T9>; rel="next"' })],
      ['/feed?limit=2&before=T9', json(posts('a', 1, 2))],
      [/before=2026/, json([])],
    ]);
    const { result } = paged('/feed');
    await waitFor(() => expect(result.current.hasMore).toBe(true));
    await act(() => result.current.loadMore());
    expect(ids(result)).toEqual(['a1', 'a2']);
    expect(calls.filter(c => c.path === '/feed').map(c => c.full)).toEqual(['/feed?limit=2', '/feed?limit=2&before=T9']);
  });

  it('keeps the list’s own query when it makes the cursor itself', async () => {
    const calls = serve([['/images/user/ada?boosts=true&limit=2', json(posts('a', 1, 2))], [/before/, json([])]]);
    const { result } = paged('/images/user/ada?boosts=true');
    await waitFor(() => expect(result.current.hasMore).toBe(true));
    await act(() => result.current.loadMore());
    expect(calls.at(-1).full).toBe('/images/user/ada?boosts=true&limit=2&before=2026-01-28');
    expect(result.current.hasMore).toBe(false);
  });
});
