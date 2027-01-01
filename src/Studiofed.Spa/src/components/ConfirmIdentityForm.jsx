import { passkeysSupported } from '../api/twoFactor';
import { secondFactorInput } from '../utils/secondFactorInput';

// The password, and with two-factor on a code (app or recovery) or a passkey, before a change to how the account signs in.
// confirming is { label, prompt }, where prompt is the step-up challenge; id prefixes the fields' ids.
export function ConfirmIdentityForm({ id, confirming, busy, password, setPassword, stepCode, setStepCode, onConfirm, onCancel }) {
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
        <label htmlFor={`${id}-password`}>Password</label>
        <input id={`${id}-password`} className="input" type="password" autoComplete="current-password" required value={password} onChange={e => setPassword(e.target.value)} />
      </div>
      {needsFactor && (
        <div className="field">
          <label htmlFor={`${id}-step-code`}>{hasApp ? 'Code from your authenticator app, or a recovery code' : 'Recovery code'}</label>
          <input id={`${id}-step-code`} className="input" {...secondFactorInput} value={stepCode} onChange={e => setStepCode(e.target.value)} />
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
