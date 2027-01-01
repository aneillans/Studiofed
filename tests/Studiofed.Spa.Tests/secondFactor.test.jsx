import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { SecondFactorForm } from '../../src/Studiofed.Spa/src/components/SecondFactorForm';
import { ConfirmIdentityForm } from '../../src/Studiofed.Spa/src/components/ConfirmIdentityForm';
import { json, serve } from './helpers';

function expectLettersToFit(input) {
  expect(input.type).toBe('text');
  expect(input.getAttribute('inputmode')).toBe('text');
  expect(input.getAttribute('autocomplete')).toBe('one-time-code');
  expect(input.maxLength).toBe(-1);
}

describe('recovery codes', () => {
  it('can be typed at sign-in with an authenticator app set up', async () => {
    const calls = serve([[/^POST .*/, json({ token: 't', user: { id: 'u1' } })]]);
    const onSignedIn = vi.fn();
    render(<SecondFactorForm prompt={{ challenge: 'c', methods: ['totp', 'recovery'] }} onSignedIn={onSignedIn} onCancel={() => {}} />);
    const input = screen.getByLabelText(/recovery code/);
    expectLettersToFit(input);

    fireEvent.change(input, { target: { value: 'abcd efgh' } });
    fireEvent.click(screen.getByText('Continue'));
    await vi.waitFor(() => expect(onSignedIn).toHaveBeenCalled());
    expect(calls[0].body).toContain('abcd efgh');
  });

  it('can be typed when confirming a change to the account', () => {
    render(
      <ConfirmIdentityForm id="x" confirming={{ label: 'Turn off', prompt: { methods: ['totp'] } }} password="" stepCode=""
        setPassword={() => {}} setStepCode={() => {}} onConfirm={() => {}} onCancel={() => {}} />
    );
    expectLettersToFit(screen.getByLabelText(/recovery code/));
  });
});
