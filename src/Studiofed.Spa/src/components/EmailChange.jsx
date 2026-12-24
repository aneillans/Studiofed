import { useCallback, useEffect, useState } from 'react';
import { cancelEmailChange, changeEmail, getEmail } from '../api/email';
import { answerStepUp, beginStepUp } from '../api/twoFactor';
import { useAuth } from '../contexts/AuthContext';
import { ConfirmIdentityForm } from './ConfirmIdentityForm';

// Change the email address: it can reset the password, so it takes the password (and second factor), and the new
// address has to be confirmed from the link sent there.
export function EmailChange() {
  const { token } = useAuth();
  // { email, pendingEmail } once loaded.
  const [status, setStatus] = useState(null);
  const [address, setAddress] = useState('');
  // Waiting for the password: { label, prompt }, where prompt is the step-up challenge.
  const [confirming, setConfirming] = useState(null);
  const [password, setPassword] = useState('');
  const [stepCode, setStepCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [changed, setChanged] = useState(false);

  const load = useCallback(async () => setStatus(await getEmail(token)), [token]);

  useEffect(() => {
    load().catch(err => setError(err.message));
  }, [load]);

  async function run(action) {
    setBusy(true);
    setError('');
    setChanged(false);
    try {
      await action();
    } catch (err) {
      if (err.name !== 'NotAllowedError') setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  const close = () => {
    setConfirming(null);
    setPassword('');
    setStepCode('');
  };

  const ask = e => {
    e.preventDefault();
    run(async () => {
      setPassword('');
      setStepCode('');
      setConfirming({ label: `Change your email address to ${address.trim()}`, prompt: await beginStepUp(token) });
    });
  };

  const confirm = usePasskey => run(async () => {
    try {
      const stepUp = await answerStepUp(confirming.prompt, { code: stepCode, usePasskey });
      const email = address.trim();
      const result = await changeEmail(token, email, password, stepUp);
      const done = result.status === 'changed';
      setStatus(current => (done ? { email, pendingEmail: null } : { ...current, pendingEmail: email }));
      setChanged(done);
      setAddress('');
      close();
    } catch (err) {
      // A used or spent challenge can't be answered again: the next try gets a new one.
      setConfirming(current => current && { ...current, prompt: null });
      beginStepUp(token).then(fresh => setConfirming(current => current && { ...current, prompt: fresh })).catch(() => {});
      throw err;
    }
  });

  const cancel = () => run(async () => {
    await cancelEmailChange(token);
    setStatus(current => ({ ...current, pendingEmail: null }));
  });

  return (
    <div className="stack stack--md">
      <span className="eyebrow">Email</span>
      {error && <div className="auth-error">{error}</div>}
      {changed && <div className="auth-message">Email address changed.</div>}
      {status && (
        <p className="muted" style={{ margin: 0, overflowWrap: 'anywhere' }}>
          {status.email ? <>Your address is {status.email}. </> : 'You have no email address. '}
          It’s private: used for signing in and password resets.
        </p>
      )}
      {status?.pendingEmail && (
        <div className="auth-message stack stack--md" style={{ overflowWrap: 'anywhere' }}>
          <span>Open the link sent to {status.pendingEmail} to finish changing it. The link works for 2 days.</span>
          <button className="btn" type="button" disabled={busy} onClick={cancel}>Cancel the change</button>
        </div>
      )}
      {confirming ? (
        <ConfirmIdentityForm
          id="email"
          confirming={confirming}
          busy={busy}
          password={password}
          setPassword={setPassword}
          stepCode={stepCode}
          setStepCode={setStepCode}
          onConfirm={confirm}
          onCancel={close}
        />
      ) : (
        <form className="stack stack--md" onSubmit={ask}>
          <div className="field">
            <label htmlFor="email-new">New email address</label>
            <input id="email-new" className="input" type="email" autoComplete="email" required value={address} onChange={e => setAddress(e.target.value)} />
          </div>
          <button className="btn" type="submit" disabled={busy}>Change email</button>
        </form>
      )}
    </div>
  );
}
