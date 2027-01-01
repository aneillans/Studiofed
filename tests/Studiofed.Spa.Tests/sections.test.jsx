import { describe, expect, it } from 'vitest';
import { act, fireEvent, screen, within } from '@testing-library/react';
import { Link, Route, Routes, useLocation, useNavigate } from 'react-router-dom';
import { ProfilePage } from '../../src/Studiofed.Spa/src/pages/ProfilePage';
import { PublicProfilePage } from '../../src/Studiofed.Spa/src/pages/PublicProfilePage';
import { AdminPage } from '../../src/Studiofed.Spa/src/pages/AdminPage';
import { USER, held, json, renderPage, serve } from './helpers';

const ADMIN = { ...USER, role: 'Admin', isStaff: true, isAdmin: true };
const MODERATOR = { ...USER, role: 'Moderator', isStaff: true, isAdmin: false };

function Around() {
  const { pathname, search } = useLocation();
  const navigate = useNavigate();
  return (
    <>
      <output data-testid="address">{pathname + search}</output>
      <button type="button" onClick={() => navigate(-1)}>Back</button>
      <Link to="/profile?tab=settings">Manage the move</Link>
      <Routes>
        <Route path="/profile" element={<ProfilePage />} />
        <Route path="/admin" element={<AdminPage />} />
        <Route path="/:handle" element={<PublicProfilePage />} />
      </Routes>
    </>
  );
}

async function open(at, user = USER) {
  serve([['/auth/me', typeof user.then === 'function' ? user : json(user)], ['/users/ada', json({ ...USER, handle: '@ada@x', actorUrl: 'x' })]]);
  renderPage(<Around />, { at, signedIn: true });
  await act(async () => {});
}

const address = () => screen.getByTestId('address').textContent;
const nav = name => within(screen.getByRole('navigation', { name }));
const current = name => nav(name).getAllByRole('link').filter(x => x.getAttribute('aria-current') === 'page').map(x => x.textContent);

describe('sections of a page', () => {
  it('follow a link to another one from the same page, and Back', async () => {
    await open('/profile');
    expect(current('Profile sections')).toEqual(['Gallery']);
    fireEvent.click(screen.getByText('Manage the move'));
    expect(current('Profile sections')).toEqual(['Settings']);
    expect(screen.getByRole('heading', { name: 'Settings' })).toBeTruthy();
    fireEvent.click(nav('Profile sections').getByText('Albums'));
    expect(address()).toBe('/profile?tab=albums');

    await act(async () => { fireEvent.click(screen.getByText('Back')); });
    expect(current('Profile sections')).toEqual(['Settings']);
    await act(async () => { fireEvent.click(screen.getByText('Back')); });
    expect(current('Profile sections')).toEqual(['Gallery']);
  });

  it('keep the rest of the address', async () => {
    await open('/profile?from=mail&tab=albums');
    fireEvent.click(nav('Profile sections').getByText('Following'));
    expect(address()).toBe('/profile?from=mail&tab=following');
    fireEvent.click(nav('Profile sections').getByText('Gallery'));
    expect(address()).toBe('/profile?from=mail');
  });

  it('open from the address in admin, though the account loads later', async () => {
    const me = held();
    await open('/admin?tab=federation', me.promise);
    expect(address()).toBe('/admin?tab=federation');
    await me.send(json(ADMIN));
    expect(current('Administration sections')).toEqual(['Federation']);
  });

  it('fall back to the first for one a moderator can’t see, or that isn’t there', async () => {
    await open('/admin?tab=federation', MODERATOR);
    expect(current('Administration sections')).toEqual(['Overview']);
    expect(nav('Administration sections').queryByText('Federation')).toBeNull();
    expect(address()).toBe('/admin');
  });

  it('are kept when a public profile settles on its own address', async () => {
    await open('/ada?tab=albums');
    expect(address()).toBe('/@ada?tab=albums');
    expect(current('Profile sections')).toEqual(['Albums']);
  });
});
