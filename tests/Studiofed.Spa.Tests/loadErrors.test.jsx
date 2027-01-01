import { describe, expect, it } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { Route, Routes } from 'react-router-dom';
import { AccountMove } from '../../src/Studiofed.Spa/src/components/AccountMove';
import { AlbumPage } from '../../src/Studiofed.Spa/src/pages/AlbumPage';
import { ProfilePage } from '../../src/Studiofed.Spa/src/pages/ProfilePage';
import { PublicProfilePage } from '../../src/Studiofed.Spa/src/pages/PublicProfilePage';
import { USER, json, offline, renderPage, serve } from './helpers';

const ADA = { ...USER, handle: '@ada@localhost', followers: 1, following: 2, posts: 3, postCount: 3, emojis: [], fields: [] };
const ALBUM = { id: 'a1', username: 'ada', title: 'Tides', kind: 'tags', tags: ['sea'], postCount: 0, isOwner: false };

// Fails until mended() is called, then gives the answer.
function broken(answer, failure = json({}, 503)) {
  let fixed = false;
  return { answer: () => (fixed ? answer : typeof failure === 'function' ? failure() : failure), mend: () => { fixed = true; } };
}

const tryAgain = () => fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
const profile = () => renderPage(<Routes><Route path="/:handle" element={<PublicProfilePage />} /></Routes>, { at: '/@ada' });
const album = () => renderPage(<Routes><Route path="/:handle/albums/:id" element={<AlbumPage />} /></Routes>, { at: '/@ada/albums/a1' });

describe('a profile', () => {
  it('that failed to load can be tried again', async () => {
    const user = broken(json(ADA), offline);
    serve([['/users/ada', user.answer], ['/images/user/ada', json([])]]);
    profile();
    await screen.findByText(/This profile couldn’t be loaded/);
    expect(screen.queryByText(/no one called/)).toBeNull();
    user.mend();
    tryAgain();
    expect(await screen.findByText('No public images yet.')).toBeTruthy();
  });

  it('that isn’t there says so', async () => {
    serve([]);
    profile();
    expect(await screen.findByText(/There’s no one called @ada here/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Try again' })).toBeNull();
  });

  it('doesn’t say there are no photos when they couldn’t be loaded', async () => {
    const photos = broken(json([]));
    serve([['/users/ada', json(ADA)], ['/images/user/ada', photos.answer]]);
    profile();
    await screen.findByText(/Their photos couldn’t be loaded/);
    expect(screen.queryByText('No public images yet.')).toBeNull();
    photos.mend();
    tryAgain();
    expect(await screen.findByText('No public images yet.')).toBeTruthy();
  });
});

describe('an album', () => {
  it('that failed to load isn’t called missing', async () => {
    const found = broken(json(ALBUM));
    serve([['/albums/a1', found.answer], ['/albums/a1/posts', json([])]]);
    album();
    await screen.findByText(/This album couldn’t be loaded/);
    expect(screen.queryByText(/doesn’t exist/)).toBeNull();
    found.mend();
    tryAgain();
    expect(await screen.findByRole('heading', { name: 'Tides' })).toBeTruthy();
  });

  it('that isn’t there says so', async () => {
    serve([]);
    album();
    expect(await screen.findByText(/This album doesn’t exist/)).toBeTruthy();
  });
});

describe('your own profile', () => {
  const routes = [['/auth/me', json(USER)], ['/users/ada', json(ADA)], ['/images/user/ada', json([])], ['/profile/followers', json([])], ['/profile/activity', json([])]];

  it('says the settings failed to load, and shows them after another try', async () => {
    const settings = broken(json({ displayName: 'Ada Lovelace' }));
    serve([['/profile', settings.answer], ...routes]);
    renderPage(<ProfilePage />, { at: '/profile?tab=settings', signedIn: true });
    await screen.findByText(/Your settings couldn’t be loaded/);
    expect(screen.queryByLabelText('Display name')).toBeNull();
    settings.mend();
    fireEvent.click(screen.getByText(/Your settings couldn’t be loaded/).parentElement.querySelector('button'));
    await waitFor(() => expect(screen.getByLabelText('Display name').value).toBe('Ada Lovelace'));
  });

  it('shows that the details of moving couldn’t be loaded', async () => {
    const details = broken(json({ aliases: [], movedTo: null, nextMoveUtc: null, followersLeft: 0 }));
    serve([['/profile/migration', details.answer], ...routes]);
    renderPage(<AccountMove />, { signedIn: true });
    await screen.findByText(/moving accounts couldn’t be loaded/);
    details.mend();
    tryAgain();
    expect(await screen.findByText('Moving here from another account')).toBeTruthy();
  });
});
