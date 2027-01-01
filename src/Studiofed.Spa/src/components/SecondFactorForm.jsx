import { useState } from 'react';
import { finishSecondFactor } from '../api/twoFactor';
import { secondFactorInput } from '../utils/secondFactorInput';
import { FormMessage } from './FormMessage';

// The second sign-in step: a code from the authenticator app, a recovery code, or the passkey.
// prompt is { challenge, methods, passkeyOptions } from the password step.
export function SecondFactorForm({ prompt, onSignedIn, onCancel }) {
  const [code, setCode] = useState('');
  const [state, setState] = useState({ busy: false, error: '' });
  const hasApp = prompt.methods.includes('totp');
  const hasPasskey = prompt.methods.includes('passkey') && prompt.passkeyOptions;

  async function answer(input) {
    setState({ busy: true, error: '' });
    try {
      const { token, user } = await finishSecondFactor(prompt.challenge, input);
      onSignedIn(token, user);
    } catch (err) {
      // A cancelled passkey prompt isn't an error worth more than a nudge.
      const error = err.name === 'NotAllowedError' ? 'The passkey prompt was closed. Try again.' : err.message;
      setState({ busy: false, error });
    }
  }

  return (
    <form
      className="stack stack--md"
      onSubmit={e => {
        e.preventDefault();
        answer({ code });
      }}
    >
      <FormMessage id="second-factor-error" error={state.error} />
      <div className="field">
        <label htmlFor="second-factor-code">{hasApp ? 'Code from your authenticator app, or a recovery code' : 'Recovery code'}</label>
        <input
          className="input"
          id="second-factor-code"
          {...secondFactorInput}
          aria-invalid={Boolean(state.error)}
          aria-describedby="second-factor-error"
          // It replaces the form they just sent, so this is where they carry on.
          // eslint-disable-next-line jsx-a11y/no-autofocus
          autoFocus={!hasPasskey}
          value={code}
          onChange={e => setCode(e.target.value)}
          required
        />
      </div>
      <button className="btn btn--primary" type="submit" disabled={state.busy} style={{ width: '100%', justifyContent: 'center' }}>
        {state.busy ? 'Checking…' : 'Continue'}
      </button>
      {hasPasskey && (
        <button className="btn" type="button" disabled={state.busy} onClick={() => answer({ passkeyOptions: prompt.passkeyOptions })} style={{ width: '100%', justifyContent: 'center' }}>
          Use a passkey
        </button>
      )}
      <p className="auth-form-footer">
        <button type="button" onClick={onCancel}>Start again</button>
      </p>
    </form>
  );
}
