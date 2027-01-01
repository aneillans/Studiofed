import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen } from '@testing-library/react';
import { Link, Route, Routes } from 'react-router-dom';
import { UploadPage } from '../../src/Studiofed.Spa/src/pages/UploadPage';
import { USER, held, json, renderPage, serve } from './helpers';

beforeEach(() => {
  URL.createObjectURL = vi.fn(() => 'blob:preview');
  URL.revokeObjectURL = vi.fn();
  // jsdom has no modal dialogs.
  HTMLDialogElement.prototype.showModal ??= function () { this.open = true; };
  HTMLDialogElement.prototype.close ??= function () { this.open = false; };
});

const file = (name, type) => new File(['x'], name, { type });

async function open(routes = []) {
  const calls = serve([['/auth/me', json(USER)], ...routes]);
  renderPage(
    <>
      <Link to="/other">Elsewhere</Link>
      <Routes><Route path="/upload" element={<UploadPage />} /><Route path="*" element={<p>Another page</p>} /></Routes>
    </>,
    { at: ['/before', '/upload'], signedIn: true }
  );
  await screen.findByText('Drag images here');
  return calls;
}

const add = (...files) => fireEvent.change(document.getElementById('file-input'), { target: { files } });
const caption = text => fireEvent.change(screen.getByLabelText(/Caption/), { target: { value: text } });
const asksBeforeUnload = () => !window.dispatchEvent(new Event('beforeunload', { cancelable: true }));

describe('choosing images', () => {
  it('takes an image the browser gives no type, and names what it leaves out', async () => {
    await open();
    add(file('IMG_1.HEIC', ''), file('notes.pdf', 'application/pdf'), file('mystery', ''));
    expect(screen.getByText('IMG_1.HEIC')).toBeTruthy();
    expect(screen.getAllByRole('alert').map(x => x.textContent).join()).toContain('Not added: notes.pdf, mystery.');
    expect(document.querySelectorAll('.upload-thumb')).toHaveLength(1);
  });

  it('says when a format can’t be previewed', async () => {
    await open();
    add(file('IMG_1.HEIC', ''));
    fireEvent.error(screen.getByAltText('Preview of image 1'));
    expect(screen.getByText(/can’t preview this format/)).toBeTruthy();
  });
});

describe('leaving the upload page', () => {
  it('doesn’t ask when there’s nothing to lose', async () => {
    await open();
    expect(asksBeforeUnload()).toBe(false);
    fireEvent.click(screen.getByText('Discard'));
    expect(await screen.findByText('Another page')).toBeTruthy();
  });

  it('asks on Discard with a caption, and keeps the draft if told to', async () => {
    await open();
    caption('Dusk');
    expect(asksBeforeUnload()).toBe(true);
    fireEvent.click(screen.getByText('Discard'));
    fireEvent.click(await screen.findByText('Keep editing'));
    await expect.poll(() => screen.queryByText('Discard this post?')).toBeNull();
    expect(screen.getByLabelText(/Caption/).value).toBe('Dusk');
  });

  it('asks when following a link with an image added, then goes there', async () => {
    await open();
    add(file('a.jpg', 'image/jpeg'));
    fireEvent.click(screen.getByText('Elsewhere'));
    await screen.findByText('Discard this post?');
    fireEvent.click(screen.getAllByText('Discard').at(-1));
    expect(await screen.findByText('Another page')).toBeTruthy();
  });

  it('doesn’t ask while the post is being published, or after', async () => {
    const answer = held();
    await open([['POST /images', answer.promise]]);
    add(file('a.jpg', 'image/jpeg'));
    await act(async () => { fireEvent.click(screen.getByText('Publish')); });
    // Closing the tab would stop it, though.
    expect(asksBeforeUnload()).toBe(true);
    await answer.send(json({ id: 'p1' }));
    await screen.findByText('Published');
    expect(asksBeforeUnload()).toBe(false);
    fireEvent.click(screen.getByText('Elsewhere'));
    expect(await screen.findByText('Another page')).toBeTruthy();
  });
});
