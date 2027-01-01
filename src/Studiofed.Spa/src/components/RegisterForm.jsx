import { useEffect, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { useAuth } from '../contexts/AuthContext';
import { fetchInvite, fetchRegistration, resendConfirmation } from '../api/registration';
import { fetchPolicyPage, fetchRules } from '../api/policies';
import { FormMessage } from './FormMessage';
import '../styles/policy-pages.css';

// The sign-up form, shaped by how registration works here: open, by approval, or closed (invite links still work
// unless they're switched off). After signing up it says what happens next.
export function RegisterForm({ inviteCode: initialInvite = '', onSignIn }) {
  const { register } = useAuth();
  const navigate = useNavigate();
  const [info, setInfo] = useState(null);
  const [invite, setInvite] = useState(null);
  const [inviteError, setInviteError] = useState('');
  const [form, setForm] = useState({ username: '', email: '', password: '', inviteCode: initialInvite, reason: '', agreement: false });
  const [rules, setRules] = useState([]);
  const [hasTerms, setHasTerms] = useState(false);
  const [error, setError] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [done, setDone] = useState(null);

  useEffect(() => {
    fetchRegistration().then(setInfo).catch(err => setError(err.message));
    // As on Mastodon, people see the rules and agree to them (and the policies) before signing up.
    fetchRules().then(setRules).catch(() => setRules([]));
    fetchPolicyPage('terms-of-service').then(page => setHasTerms(page.published)).catch(() => setHasTerms(false));
  }, []);

  // Check the invite as it's typed or arrives in the link, to say who it's from (or that it doesn't work).
  useEffect(() => {
    const code = form.inviteCode.trim();
    if (!code) {
      setInvite(null);
      setInviteError('');
      return undefined;
    }
    let cancelled = false;
    const timer = setTimeout(() => {
      fetchInvite(code)
        .then(found => { if (!cancelled) { setInvite(found); setInviteError(''); } })
        .catch(err => { if (!cancelled) { setInvite(null); setInviteError(err.message); } });
    }, 300);
    return () => { cancelled = true; clearTimeout(timer); };
  }, [form.inviteCode]);

  if (!info) return <><FormMessage error={error} />{!error && <p className="field-hint">Loading…</p>}</>;

  if (done) return <SignUpDone status={done} email={form.email} onSignIn={onSignIn} />;

  const closed = info.mode === 'closed';
  const showInvite = info.invitesEnabled && (closed || Boolean(initialInvite) || Boolean(form.inviteCode));
  const needsApproval = info.mode !== 'open' && !(invite && !invite.needsApproval);
  const canSubmit = !closed || Boolean(invite);
  const set = key => e => setForm(f => ({ ...f, [key]: e.target.value }));

  if (closed && !info.invitesEnabled) {
    return (
      <div className="auth-note">
        <p style={{ margin: 0 }}>{info.closedMessage || 'Registration is closed.'}</p>
      </div>
    );
  }

  async function handleSubmit(e) {
    e.preventDefault();
    setError('');
    setSubmitting(true);
    try {
      const status = await register(form);
      if (status === 'signed-in') navigate(invite?.autoFollow ? `/@${invite.invitedBy}` : '/feed');
      else setDone(status);
    } catch (err) {
      setError(err.message);
    } finally {
      setSubmitting(false);
    }
  }

  return (
    <form onSubmit={handleSubmit}>
      <FormMessage error={error} />
      {closed && !invite && (
        <div className="auth-note">
          {info.closedMessage && <p style={{ margin: '0 0 6px' }}>{info.closedMessage}</p>}
          <p style={{ margin: 0 }}>Sign-ups here are by invite. Ask someone with an account for an invite link.</p>
        </div>
      )}
      {!closed && info.mode === 'approval' && !invite && (
        <p className="field-hint register-note">An admin reviews each new account before it can be used.</p>
      )}

      {showInvite && (
        <div className="field">
          <label htmlFor="reg-invite">Invite code</label>
          <input
            className="input"
            id="reg-invite"
            type="text"
            autoComplete="off"
            placeholder="aBcD3fGh"
            value={form.inviteCode}
            onChange={set('inviteCode')}
            aria-describedby="reg-invite-hint"
          />
          <span className="field-hint" id="reg-invite-hint">
            {invite
              ? `Invited by @${invite.invitedBy}${invite.autoFollow ? ', whom you’ll follow' : ''}.${invite.needsApproval ? ' An admin still reviews the account.' : ''}`
              : inviteError || 'From the invite link you were sent.'}
          </span>
        </div>
      )}

      {canSubmit && (
        <>
          <div className="field">
            <label htmlFor="reg-username">Username</label>
            <input
              className="input"
              id="reg-username"
              type="text"
              autoComplete="username"
              placeholder="yourname"
              minLength={3}
              maxLength={30}
              pattern="[A-Za-z0-9_]+"
              title="3 to 30 letters, numbers or underscores"
              aria-describedby="reg-username-hint"
              value={form.username}
              onChange={set('username')}
              required
            />
            <span className="field-hint" id="reg-username-hint">Letters, numbers and underscores. This is your @handle and profile address.</span>
          </div>
          <div className="field">
            <label htmlFor="reg-email">Email</label>
            <input className="input" id="reg-email" type="email" autoComplete="email" placeholder="you@example.com" value={form.email} onChange={set('email')} required />
            {info.emailConfirmation && <span className="field-hint">We&apos;ll send a link to confirm it.</span>}
          </div>
          <div className="field">
            <label htmlFor="reg-pw">Password</label>
            <input
              className="input"
              id="reg-pw"
              type="password"
              autoComplete="new-password"
              placeholder="••••••••"
              minLength={info.minPasswordLength}
              value={form.password}
              onChange={set('password')}
              required
            />
            <span className="field-hint">At least {info.minPasswordLength} characters.</span>
          </div>
          {needsApproval && (
            <div className="field">
              <label htmlFor="reg-reason">
                Why do you want to join?
                {!info.requireReason && <span style={{ color: 'var(--faint)', textTransform: 'none', letterSpacing: 0 }}> (optional)</span>}
              </label>
              <textarea
                className="input"
                id="reg-reason"
                rows={3}
                maxLength={info.maxReasonLength}
                value={form.reason}
                onChange={set('reason')}
                required={info.requireReason}
              />
              <span className="field-hint">Helps whoever reviews your application.</span>
            </div>
          )}
          {rules.length > 0 && (
            <div className="register-rules">
              <h2 className="register-rules__title">Server rules</h2>
              <ol className="rules-list rules-list--compact">
                {rules.map(rule => (
                  <li key={rule.id}>
                    <span className="rules-list__text">{rule.text}</span>
                    {rule.hint && <span className="rules-list__hint">{rule.hint}</span>}
                  </li>
                ))}
              </ol>
            </div>
          )}
          <label className="profile-toggle register-agreement">
            <input
              type="checkbox"
              checked={form.agreement}
              onChange={e => setForm(f => ({ ...f, agreement: e.target.checked }))}
              required
            />
            <span>
              I agree to the {rules.length > 0 ? 'server rules above, the ' : ''}
              <a href="/privacy-policy" target="_blank" rel="noopener">privacy policy</a>
              {hasTerms && <> and the <a href="/terms-of-service" target="_blank" rel="noopener">terms of service</a></>}.
            </span>
          </label>
          <button className="btn btn--primary" type="submit" disabled={submitting || !form.agreement} style={{ width: '100%', justifyContent: 'center' }}>
            {submitting ? 'Creating account…' : needsApproval ? 'Apply for an account' : 'Create account'}
          </button>
        </>
      )}
      <p className="auth-form-footer">
        Already have an account?{' '}
        <button type="button" onClick={onSignIn}>Sign in</button>
      </p>
    </form>
  );
}

// What happens next after signing up: confirm the email, wait for review, or both.
function SignUpDone({ status, email, onSignIn }) {
  return (
    <div className="stack stack--sm">
      {status === 'confirm-email' ? (
        <>
          <h2 className="signup-done__title">Check your email</h2>
          <p className="signup-done__text">We&apos;ve sent a link to <strong>{email}</strong>. Follow it to confirm your address{' '}and finish signing up.</p>
          <ResendConfirmation email={email} />
        </>
      ) : (
        <>
          <h2 className="signup-done__title">Application received</h2>
          <p className="signup-done__text">An admin will review your account. You&apos;ll get an email at <strong>{email}</strong> when it&apos;s ready.</p>
        </>
      )}
      <p className="auth-form-footer"><button type="button" onClick={onSignIn}>Back to sign in</button></p>
    </div>
  );
}

// A button that asks for another confirmation link (the API never says whether the address exists).
export function ResendConfirmation({ email }) {
  const [state, setState] = useState('');

  async function resend() {
    setState('sending');
    try {
      await resendConfirmation(email);
      setState('sent');
    } catch {
      setState('error');
    }
  }

  return (
    <p className="field-hint">
      {state === 'sent' ? 'Sent. It can take a minute to arrive.'
        : state === 'error' ? 'That didn’t work. Try again in a moment.'
          : <>No email? <button type="button" className="linklike" onClick={resend} disabled={state === 'sending'}>Send it again</button></>}
    </p>
  );
}
