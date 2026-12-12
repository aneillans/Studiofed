import { useCallback, useEffect, useState } from 'react';
import { useAuth } from '../contexts/AuthContext';
import {
  addPasskey,
  beginTotp,
  confirmTotp,
  disableTotp,
  getTwoFactor,
  newRecoveryCodes,
  passkeysSupported,
  removePasskey,
} from '../api/twoFactor';

// Two-factor sign-in: an authenticator app, passkeys, and recovery codes for when both are lost.
// Turning things off, and new recovery codes, ask for the password again.
export function TwoFactorSettings() {
  const { token, refreshUser } = useAuth();
  const [status, setStatus] = useState(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  // Setting up the app: { secret, uri, qr }.
  const [setup, setSetup] = useState(null);
  const [code, setCode] = useState('');
  // Recovery codes just made, shown once.
  const [codes, setCodes] = useState(null);
  const [passkeyName, setPasskeyName] = useState('');
  // An action waiting for the password: { kind: 'disable-totp' | 'recovery-codes' | 'remove-passkey', id?, label }.
  const [confirming, setConfirming] = useState(null);
  const [password, setPassword] = useState('');

  const load = useCallback(async () => {
    try {
      setStatus(await getTwoFactor(token));
    } catch (err) {
      setError(err.message);
    }
  }, [token]);

  useEffect(() => {
    load();
  }, [load]);

  async function run(action) {
    setBusy(true);
    setError('');
    try {
      await action();
      await load();
      // The signed-in user carries whether two-factor is on (and whether an admin still needs it).
      await refreshUser();
    } catch (err) {
      if (err.name !== 'NotAllowedError') setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  const startApp = () => run(async () => {
    const { secret, uri } = await beginTotp(token);
    // Loaded here: only setting up an app needs it.
    const { default: QRCode } = await import('qrcode');
    setSetup({ secret, uri, qr: await QRCode.toDataURL(uri, { margin: 1, width: 200 }) });
    setCode('');
  });

  const confirmApp = e => {
    e.preventDefault();
    run(async () => {
      const result = await confirmTotp(token, code);
      setSetup(null);
      if (result.recoveryCodes.length) setCodes(result.recoveryCodes);
    });
  };

  const createPasskey = e => {
    e.preventDefault();
    run(async () => {
      const result = await addPasskey(token, passkeyName.trim() || 'Passkey');
      setPasskeyName('');
      if (result.recoveryCodes.length) setCodes(result.recoveryCodes);
    });
  };

  const confirmWithPassword = e => {
    e.preventDefault();
    const { kind, id } = confirming;
    run(async () => {
      if (kind === 'disable-totp') await disableTotp(token, password);
      if (kind === 'remove-passkey') await removePasskey(token, id, password);
      if (kind === 'recovery-codes') setCodes((await newRecoveryCodes(token, password)).recoveryCodes);
      setConfirming(null);
      setPassword('');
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
          <button className="btn" type="button" onClick={() => setCodes(null)}>I’ve saved them</button>
        </div>
      )}

      {/* Authenticator app */}
      <strong>Authenticator app</strong>
      {status.totpEnabled && (
        <button className="btn" type="button" disabled={busy} onClick={() => setConfirming({ kind: 'disable-totp', label: 'Turn off the authenticator app' })}>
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
              <button className="btn" type="button" disabled={busy} onClick={() => setConfirming({ kind: 'remove-passkey', id: passkey.id, label: `Remove ${passkey.name}` })}>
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
          <button className="btn" type="button" disabled={busy} onClick={() => setConfirming({ kind: 'recovery-codes', label: 'Make new recovery codes' })}>
            Make new codes
          </button>
        </>
      )}

      {confirming && (
        <form className="stack stack--md" onSubmit={confirmWithPassword}>
          <span>{confirming.label}: enter your password.</span>
          <div className="field">
            <label htmlFor="two-factor-password">Password</label>
            <input id="two-factor-password" className="input" type="password" autoComplete="current-password" required value={password} onChange={e => setPassword(e.target.value)} />
          </div>
          <button className="btn" type="submit" disabled={busy}>Confirm</button>
          <button className="btn" type="button" disabled={busy} onClick={() => { setConfirming(null); setPassword(''); }}>Cancel</button>
        </form>
      )}
    </div>
  );
}
