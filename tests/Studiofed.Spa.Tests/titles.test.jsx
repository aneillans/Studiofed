import { beforeEach, describe, expect, it } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { App } from '../../src/Studiofed.Spa/src/App';
import { postTitle } from '../../src/Studiofed.Spa/src/utils/postText';
import { held, json, serve } from './helpers';

const post = { id: 'p1', username: 'ada', displayName: 'Ada', caption: 'Dusk over the harbour', visibility: 'Public', media: [] };

async function open(at, routes = []) {
  window.history.replaceState(null, '', at);
  serve([...routes, ['/instance/branding', json({ name: 'Prints', landing: 'default' })], ['/images', json([])], ['/tags/trending', json([])], ['/policies/about', json({ title: 'About', html: '<p>Hi</p>' })]]);
  render(<App />);
  await act(async () => {});
}

describe('page titles', () => {
  beforeEach(() => { document.title = ''; });

  it('name the page and the site, and go back to the site’s own', async () => {
    await open('/explore');
    await waitFor(() => expect(document.title).toBe('Explore · Prints'));
    fireEvent.click(screen.getAllByRole('link', { name: /Home|Prints/ })[0]);
    await waitFor(() => expect(document.title).not.toContain('Explore'));
  });

  it('are the site’s own on the home page', async () => {
    await open('/');
    await waitFor(() => expect(document.title).toBe('Prints — gallery-first photography'));
  });

  it('use a photo’s caption once it has loaded', async () => {
    const answer = held();
    await open('/photo/p1', [['/images/p1', answer.promise]]);
    expect(document.title).toBe('Photo · Prints');
    await answer.send(json(post));
    await waitFor(() => expect(document.title).toBe('Dusk over the harbour · Prints'));
  });

  it('never give away a caption behind a content warning', () => {
    expect(postTitle({ ...post, contentWarning: 'Spiders' })).toBe('CW: Spiders');
    expect(postTitle({ ...post, caption: '' })).toBe('Photo by @ada');
    const long = postTitle({ ...post, caption: 'a'.repeat(200) });
    expect(Array.from(long)).toHaveLength(60);
    expect(long.endsWith('…')).toBe(true);
  });
});

describe('opening another page', () => {
  it('moves focus to its heading', async () => {
    await open('/');
    const link = screen.getAllByRole('link', { name: 'Explore' })[0];
    link.focus();
    fireEvent.click(link);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('heading', { level: 1, name: 'Explore' })));
  });

  it('leaves focus alone on the first page', async () => {
    await open('/explore');
    expect(document.activeElement).toBe(document.body);
  });
});
