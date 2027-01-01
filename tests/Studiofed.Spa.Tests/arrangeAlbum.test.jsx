import { describe, expect, it } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { Route, Routes } from 'react-router-dom';
import { AlbumPage } from '../../src/Studiofed.Spa/src/pages/AlbumPage';
import { USER, json, renderPage, serve } from './helpers';

const ALBUM = { id: 'a1', username: 'ada', title: 'Night', kind: 'manual', tags: [], postCount: 3, isOwner: true };
const POSTS = ['one', 'two', 'three'].map((caption, i) => ({ id: caption, caption, username: 'ada', visibility: 'Public', albumPosition: i, mediaUrl: `/api/media/${caption}` }));

// The album opened for arranging. `all` answers the request for every post, `order` the one that saves.
async function arrange({ all = json(POSTS), order = json({}) } = {}) {
  const calls = serve([
    ['/auth/me', json(USER)],
    ['/albums/a1', json(ALBUM)],
    [/^GET \/albums\/a1\/posts\?limit=100/, all],
    ['/albums/a1/posts', json(POSTS)],
    ['PUT /albums/a1/order', order],
    [/^DELETE \/albums\/a1\/posts\//, json({})],
  ]);
  renderPage(<Routes><Route path="/:handle/albums/:id" element={<AlbumPage />} /></Routes>, { at: '/@ada/albums/a1', signedIn: true });
  fireEvent.click(await screen.findByText('Arrange'));
  return { calls, saves: () => calls.filter(c => c.method === 'PUT').map(c => JSON.parse(c.body).postIds) };
}

const captions = () => [...document.querySelectorAll('.album-arrange__caption')].map(x => x.textContent);

describe('arranging an album', () => {
  it('saves the new order on Done', async () => {
    const { saves } = await arrange();
    fireEvent.click((await screen.findAllByLabelText('Move later'))[0]);
    fireEvent.click(screen.getByText('Done'));
    expect(await screen.findByText('Arrange')).toBeTruthy();
    expect(saves()).toEqual([['two', 'one', 'three']]);
  });

  it('saves nothing when nothing moved, or the moves were undone', async () => {
    const { saves } = await arrange();
    fireEvent.click((await screen.findAllByLabelText('Move later'))[0]);
    expect(captions()).toEqual(['two', 'one', 'three']);
    fireEvent.click(screen.getByText('Undo moves'));
    expect(captions()).toEqual(['one', 'two', 'three']);
    expect(screen.queryByText('Undo moves')).toBeNull();
    fireEvent.click(screen.getByText('Done'));
    await screen.findByText('Arrange');
    expect(saves()).toEqual([]);
  });

  it('keeps moves made before a removal', async () => {
    const { saves } = await arrange();
    fireEvent.click((await screen.findAllByLabelText('Move later'))[1]);
    fireEvent.click(screen.getAllByText('Remove')[0]);
    await expect.poll(captions).toEqual(['three', 'two']);
    fireEvent.click(screen.getByText('Done'));
    await screen.findByText('Arrange');
    expect(saves()).toEqual([['three', 'two']]);
  });

  it('stays open with the moves when they can’t be saved', async () => {
    await arrange({ order: json({ error: 'Not now' }, 500) });
    fireEvent.click((await screen.findAllByLabelText('Move later'))[0]);
    fireEvent.click(screen.getByText('Done'));
    await waitFor(() => expect(screen.getAllByRole('alert').some(x => x.textContent)).toBe(true));
    expect(captions()).toEqual(['two', 'one', 'three']);
  });

  it('offers nothing to save when the posts didn’t load', async () => {
    let tries = 0;
    await arrange({ all: () => (++tries === 1 ? json({ error: 'Not now' }, 500) : json(POSTS)) });
    fireEvent.click(await screen.findByText('Try again'));
    expect(await screen.findByText('Done')).toBeTruthy();
    expect(captions()).toEqual(['one', 'two', 'three']);
  });
});
