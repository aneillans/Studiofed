import { useCallback, useEffect, useState } from 'react';
import { useAuth } from '../contexts/AuthContext';
import { StaleNotice } from './StaleNotice';
import {
  addPasskey,
  answerStepUp,
  beginStepUp,
  beginTotp,
  confirmTotp,
  disableTotp,
  getTwoFactor,
  newRecoveryCodes,
  passkeysSupported,
  removePasskey,
} from '../api/twoFactor';

// Two-factor sign-in: an authenticator app, passkeys, and recovery codes for when both are lost.
// Turning things off, new recovery codes and adding a passkey ask for the password again and, with two-factor on, a
// code or passkey too, so a session left signed in somewhere can't change how the account signs in.
// onCodesShown is told whether new recovery codes are on screen, for a page that would otherwise close this one.
export function TwoFactorSettings({ onCodesShown }) {
  const { token, refreshUser } = useAuth();
  const [status, setStatus] = useState(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  // Setting up the app: { secret, uri, qr }.
  const [setup, setSetup] = useState(null);
  const [code, setCode] = useState('');
  // Recovery codes just made, shown once.
  const [codes, setCodes] = useState(null);
  useEffect(() => {
    if (!codes || !onCodesShown) return undefined;
    onCodesShown(true);
    return () => onCodesShown(false);
  }, [codes, onCodesShown]);

  // The browser asks before a reload or leaving the site, which would lose them.
  useEffect(() => {
    if (!codes) return undefined;
    const ask = event => event.preventDefault();
    window.addEventListener('beforeunload', ask);
    return () => window.removeEventListener('beforeunload', ask);
  }, [codes]);

  const [passkeyName, setPasskeyName] = useState('');
  // An action waiting for confirmation: { kind: 'disable-totp' | 'recovery-codes' | 'remove-passkey' | 'add-passkey',
  // id?, name?, label, prompt }, where prompt is the step-up challenge (its methods are empty with two-factor off).
  const [confirming, setConfirming] = useState(null);
  const [password, setPassword] = useState('');
  const [stepCode, setStepCode] = useState('');

  // A change was saved, but the details here are from before it.
  const [stale, setStale] = useState(false);

  const load = useCallback(async () => {
    setStatus(await getTwoFactor(token));
    setStale(false);
  }, [token]);

  useEffect(() => {
    load().catch(err => setError(err.message));
  }, [load]);

  // Runs one step. Those that only open a form or show a code pass changes: false, as there is nothing to load again.
  async function run(action, { changes = true } = {}) {
    setBusy(true);
    setError('');
    try {
      await action();
      if (changes) {
        await load().catch(() => setStale(true));
        // The signed-in user carries whether two-factor is on (and whether an admin still needs it).
        await refreshUser();
      }
    } catch (err) {
      if (err.name !== 'NotAllowedError') setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  async function refresh() {
    setBusy(true);
    await load().catch(() => {});
    setBusy(false);
  }

  const startApp = () => run(async () => {
    const { secret, uri } = await beginTotp(token);
    // Loaded here: only setting up an app needs it.
    const { default: QRCode } = await import('qrcode');
    setSetup({ secret, uri, qr: await QRCode.toDataURL(uri, { margin: 1, width: 200 }) });
    setCode('');
  }, { changes: false });

  const confirmApp = e => {
    e.preventDefault();
    run(async () => {
      const result = await confirmTotp(token, code);
      setSetup(null);
      if (result.recoveryCodes.length) setCodes(result.recoveryCodes);
    });
  };

  // Opens the confirmation for an action, with a fresh step-up challenge.
  const ask = action => run(async () => {
    setPassword('');
    setStepCode('');
    setConfirming({ ...action, prompt: await beginStepUp(token) });
  }, { changes: false });

  const closeConfirmation = () => {
    setConfirming(null);
    setPassword('');
    setStepCode('');
  };

  const createPasskey = e => {
    e.preventDefault();
    ask({ kind: 'add-passkey', name: passkeyName.trim() || 'Passkey', label: 'Add a passkey' });
  };

  const confirm = usePasskey => {
    const { kind, id, name, prompt } = confirming;
    run(async () => {
      try {
        const stepUp = await answerStepUp(prompt, { code: stepCode, usePasskey });
        if (kind === 'disable-totp') await disableTotp(token, password, stepUp);
        if (kind === 'remove-passkey') await removePasskey(token, id, password, stepUp);
        if (kind === 'recovery-codes') setCodes((await newRecoveryCodes(token, password, stepUp)).recoveryCodes);
        if (kind === 'add-passkey') {
          const result = await addPasskey(token, name, password, stepUp);
          setPasskeyName('');
          if (result.recoveryCodes.length) setCodes(result.recoveryCodes);
        }
        closeConfirmation();
      } catch (err) {
        // A used or spent challenge can't be answered again: the next try gets a new one.
        setConfirming(current => current && { ...current, prompt: null });
        beginStepUp(token).then(fresh => setConfirming(current => current && { ...current, prompt: fresh })).catch(() => {});
        throw err;
      }
    });
  };

  if (!status) {
    return (
      <div className="stack stack--md">
        <span className="eyebrow">Two-factor sign-in</span>
        {error ? <div className="auth-error">{error}</div> : <p className="muted">Loading…</p>}
      </div>
    );
  }

  return (
    <div className="stack stack--md">
      <span className="eyebrow">Two-factor sign-in</span>
      {status.required && (
        <div className="auth-error">Admin accounts must use two-factor sign-in. Set up an authenticator app or a passkey to carry on.</div>
      )}
      {stale && <StaleNotice busy={busy} onRefresh={refresh} />}
      {error && <div className="auth-error">{error}</div>}
      <p className="muted" style={{ margin: 0 }}>
        {status.enabled
          ? 'On. Signing in with your password also needs a code from your app, a passkey or a recovery code.'
          : 'Off. Add an authenticator app or a passkey so a password alone can’t sign in.'}
      </p>

      {codes && (
        <div className="auth-message stack stack--md">
          <span>Save these recovery codes somewhere safe. Each signs in once if you lose your app and passkeys. They won’t be shown again.</span>
          <pre style={{ margin: 0, fontSize: '14px', columns: 2 }}>{codes.join('\n')}</pre>
          <button className="btn" type="button" disabled={busy} onClick={() => setCodes(null)}>I’ve saved them</button>
        </div>
      )}

      {/* Authenticator app */}
      <strong>Authenticator app</strong>
      {status.totpEnabled && (
        <button className="btn" type="button" disabled={busy} onClick={() => ask({ kind: 'disable-totp', label: 'Turn off the authenticator app' })}>
          Turn off
        </button>
      )}
      {!status.totpEnabled && !setup && (
        <button className="btn" type="button" disabled={busy} onClick={startApp}>Set up an authenticator app</button>
      )}
      {setup && (
        <form className="stack stack--md" onSubmit={confirmApp}>
          <p className="muted" style={{ margin: 0 }}>Scan this with your authenticator app, then enter the code it shows.</p>
          <img src={setup.qr} alt="QR code for your authenticator app" width="200" height="200" />
          <p className="muted" style={{ margin: 0, fontSize: '13px', wordBreak: 'break-all' }}>Or enter this key: <code>{setup.secret}</code></p>
          <div className="field">
            <label htmlFor="totp-code">Code</label>
            <input id="totp-code" className="input" inputMode="numeric" autoComplete="one-time-code" required value={code} onChange={e => setCode(e.target.value)} />
          </div>
          <button className="btn" type="submit" disabled={busy}>Turn on</button>
          <button className="btn" type="button" disabled={busy} onClick={() => setSetup(null)}>Cancel</button>
        </form>
      )}

      {/* Passkeys */}
      <strong>Passkeys</strong>
      {status.passkeys.length > 0 && (
        <ul className="stack stack--md" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
          {status.passkeys.map(passkey => (
            <li key={passkey.id} style={{ display: 'flex', alignItems: 'center', gap: '12px', justifyContent: 'space-between' }}>
              <span>
                {passkey.name}
                <span className="muted" style={{ fontSize: '13px' }}>
                  {' · added '}{new Date(passkey.createdUtc).toLocaleDateString()}
                  {passkey.lastUsedUtc && <>{' · last used '}{new Date(passkey.lastUsedUtc).toLocaleDateString()}</>}
                </span>
              </span>
              <button className="btn" type="button" disabled={busy} onClick={() => ask({ kind: 'remove-passkey', id: passkey.id, label: `Remove ${passkey.name}` })}>
                Remove
              </button>
            </li>
          ))}
        </ul>
      )}
      {passkeysSupported() ? (
        <form className="stack stack--md" onSubmit={createPasskey}>
          <div className="field">
            <label htmlFor="passkey-name">Name</label>
            <input id="passkey-name" className="input" placeholder="Laptop" maxLength={64} value={passkeyName} onChange={e => setPasskeyName(e.target.value)} />
          </div>
          <button className="btn" type="submit" disabled={busy}>Add a passkey</button>
        </form>
      ) : (
        <p className="muted" style={{ margin: 0 }}>This browser can’t make passkeys.</p>
      )}

      {/* Recovery codes */}
      {status.enabled && (
        <>
          <strong>Recovery codes</strong>
          <p className="muted" style={{ margin: 0 }}>{status.recoveryCodesLeft} left.</p>
          <button className="btn" type="button" disabled={busy} onClick={() => ask({ kind: 'recovery-codes', label: 'Make new recovery codes' })}>
            Make new codes
          </button>
        </>
      )}

      {confirming && (
        <ConfirmForm
          confirming={confirming}
          busy={busy}
          password={password}
          setPassword={setPassword}
          stepCode={stepCode}
          setStepCode={setStepCode}
          onConfirm={confirm}
          onCancel={closeConfirmation}
        />
      )}
    </div>
  );
}

// The password, and with two-factor on a code (app or recovery) or a passkey, before a change to how the account signs in.
function ConfirmForm({ confirming, busy, password, setPassword, stepCode, setStepCode, onConfirm, onCancel }) {
  const methods = confirming.prompt?.methods || [];
  const needsFactor = methods.length > 0;
  const hasApp = methods.includes('totp');
  const canUsePasskey = methods.includes('passkey') && confirming.prompt?.passkeyOptions && passkeysSupported();
  const ready = Boolean(confirming.prompt);

  return (
    <form className="stack stack--md" onSubmit={e => { e.preventDefault(); onConfirm(false); }}>
      <span>
        {confirming.label}: enter your password
        {needsFactor ? (canUsePasskey ? ', then a code or your passkey.' : ', then a code.') : '.'}
      </span>
      <div className="field">
        <label htmlFor="two-factor-password">Password</label>
        <input id="two-factor-password" className="input" type="password" autoComplete="current-password" required value={password} onChange={e => setPassword(e.target.value)} />
      </div>
      {needsFactor && (
        <div className="field">
          <label htmlFor="two-factor-step-code">{hasApp ? 'Code from your authenticator app, or a recovery code' : 'Recovery code'}</label>
          <input id="two-factor-step-code" className="input" inputMode={hasApp ? 'numeric' : 'text'} autoComplete="one-time-code" value={stepCode} onChange={e => setStepCode(e.target.value)} />
        </div>
      )}
      <button className="btn" type="submit" disabled={busy || !ready || (needsFactor && !stepCode.trim())}>Confirm</button>
      {canUsePasskey && (
        <button className="btn" type="button" disabled={busy || !ready || !password} onClick={() => onConfirm(true)}>Confirm with a passkey</button>
      )}
      <button className="btn" type="button" disabled={busy} onClick={onCancel}>Cancel</button>
    </form>
  );
}
