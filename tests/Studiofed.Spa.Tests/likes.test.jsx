import { describe, expect, it } from 'vitest';
import { act, fireEvent, screen } from '@testing-library/react';
import { useLike } from '../../src/Studiofed.Spa/src/hooks/useLike';
import { useBoost } from '../../src/Studiofed.Spa/src/hooks/useBoost';
import { USER, held, json, offline, renderPage, serve } from './helpers';

const POST = { id: 'p1', likeCount: 3, likedByMe: false, boostCount: 1, boostedByMe: true };

function Buttons({ post }) {
  const like = useLike(post, 'token');
  const boost = useBoost(post, 'token');
  return (
    <>
      <button type="button" aria-pressed={like.liked} onClick={like.toggle}>Like {like.count}</button>
      <button type="button" aria-pressed={boost.boosted} onClick={boost.toggle}>Boost {boost.count}</button>
    </>
  );
}

const button = name => screen.getByRole('button', { name });

describe('likes and boosts', () => {
  async function likeWith(answer, user = USER) {
    serve([['/auth/me', json(user)], ['POST /images/p1/like', answer], ['DELETE /images/p1/boost', answer]]);
    renderPage(<Buttons post={POST} />, { signedIn: true });
    await act(async () => {});
    fireEvent.click(button(/Like/));
    return screen.findByText(/Dismiss/);
  }

  it('shows the change at once, then the server’s count', async () => {
    const saved = held();
    serve([['POST /images/p1/like', saved.promise]]);
    renderPage(<Buttons post={POST} />);
    fireEvent.click(button('Like 3'));
    expect(button('Like 4').getAttribute('aria-pressed')).toBe('true');
    await saved.send(json({ likeCount: 9, likedByMe: true }));
    expect(button('Like 9')).toBeTruthy();
    expect(screen.queryByText('Dismiss')).toBeNull();
  });

  it.each([
    ['offline', offline, 'Couldn’t save that. Try again.'],
    ['a server error', json({ error: 'Database down.' }, 500), 'Couldn’t save that. Try again.'],
    ['a deleted post', json({}, 404), 'This post isn’t available any more.'],
    ['a refusal', json({ error: 'You can’t like this.' }, 422), 'You can’t like this.'],
    ['an answer that says otherwise', json({ likeCount: 3, likedByMe: false }), 'Couldn’t save that. Try again.'],
  ])('goes back and says why: %s', async (_, answer, text) => {
    await likeWith(answer);
    expect(screen.getByText(text)).toBeTruthy();
    expect(button('Like 3').getAttribute('aria-pressed')).toBe('false');
  });

  it('links to signing in when the session has ended', async () => {
    await likeWith(json({}, 401));
    expect(screen.getByRole('link', { name: 'Sign in' }).getAttribute('href')).toBe('/auth');
  });

  it('links a moved account to its settings', async () => {
    await likeWith(json({ error: 'This account has moved.' }, 403), { ...USER, movedToUri: 'https://elsewhere.example/ada' });
    expect(screen.getByText('This account has moved.')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Settings' }).getAttribute('href')).toBe('/profile?tab=settings');
  });

  it('says the same thing once', async () => {
    await likeWith(offline);
    fireEvent.click(button(/Like/));
    fireEvent.click(button(/Boost/));
    await act(async () => {});
    expect(screen.getAllByText('Couldn’t save that. Try again.')).toHaveLength(1);
    expect(button('Boost 1').getAttribute('aria-pressed')).toBe('true');
  });
});
