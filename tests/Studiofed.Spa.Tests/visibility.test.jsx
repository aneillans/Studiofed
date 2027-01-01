import { describe, expect, it } from 'vitest';
import { act, fireEvent, screen } from '@testing-library/react';
import { PostEditForm } from '../../src/Studiofed.Spa/src/components/PostEditForm';
import { UploadPage } from '../../src/Studiofed.Spa/src/pages/UploadPage';
import { USER, json, renderPage, serve } from './helpers';

const chip = name => screen.getByRole('button', { name });

describe('a post for its author alone', () => {
  it('can be chosen for a new post', async () => {
    serve([['/auth/me', json(USER)]]);
    renderPage(<UploadPage />, { signedIn: true });
    fireEvent.click(await screen.findByRole('button', { name: 'Only you' }));
    expect(chip('Only you').getAttribute('aria-pressed')).toBe('true');
    expect(screen.getByText(/Nobody else can see this work/)).toBeTruthy();
  });

  it('can be chosen in the edit form, with a warning when other servers have the post', async () => {
    const calls = serve([['PATCH /images/p1', json({})]]);
    renderPage(<PostEditForm post={{ id: 'p1', visibility: 'Public', federated: true }} token="t" onSaved={() => {}} onCancel={() => {}} />);
    fireEvent.click(chip('Only you'));
    expect(screen.getByText(/may refuse it later/)).toBeTruthy();
    await act(async () => { fireEvent.click(chip('Save changes')); });
    expect(JSON.parse(calls.find(c => c.method === 'PATCH').body)).toEqual({ visibility: 'Private' });
  });

  it('shows as chosen when it’s edited', () => {
    serve([]);
    renderPage(<PostEditForm post={{ id: 'p1', visibility: 'Private' }} token="t" onSaved={() => {}} onCancel={() => {}} />);
    expect(chip('Only you').getAttribute('aria-pressed')).toBe('true');
  });
});
