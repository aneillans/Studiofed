import { useEffect, useMemo, useState } from 'react';
import { Navigate, useLocation } from 'react-router-dom';
import { useAuth } from '../contexts/AuthContext';
import { decideAuthorization, describeAuthorization } from '../api/apps';
import '../styles/authorize-page.css';

const PASSED_THROUGH = ['client_id', 'redirect_uri', 'scope', 'response_type', 'code_challenge', 'code_challenge_method', 'state'];

// /oauth/authorize: an app asks to act for the signed-in person, who approves or refuses (OAuth authorization code).
// Signed-out visitors sign in first and come back here.
export function AuthorizePage() {
  const { user, token } = useAuth();
  const location = useLocation();
  const params = useMemo(() => {
    const query = new URLSearchParams(location.search);
    return Object.fromEntries(PASSED_THROUGH.map(k => [k, query.get(k)]).filter(([, v]) => v !== null));
  }, [location.search]);
  const [request, setRequest] = useState(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [code, setCode] = useState('');

  useEffect(() => {
    describeAuthorization(location.search).then(setRequest).catch(err => setError(err.message));
  }, [location.search]);

  // No token: sign in first. (An expired one is cleared by AuthContext, which lands here too.)
  if (!token) {
    return <Navigate to={`/auth?next=${encodeURIComponent(location.pathname + location.search)}`} replace />;
  }

  async function decide(approve) {
    setBusy(true);
    setError('');
    try {
      const result = await decideAuthorization(token, params, approve);
      if (result.redirectTo) {
        window.location.assign(result.redirectTo);
        return;
      }
      if (result.code) setCode(result.code);
      else setError('You refused. You can close this page.');
    } catch (err) {
      setError(err.message);
    }
    setBusy(false);
  }

  return (
    <div className="auth-wrap">
      <div className="auth-card authorize">
        <div className="auth-card__brand">
          <svg width="26" height="26" aria-hidden="true"><use href="#i-aperture" /></svg>
          <span className="auth-card__brand-word">Studiofed</span>
        </div>
        {error && <div className="auth-error">{error}</div>}
        {code ? (
          <div className="stack stack--sm">
            <p>Copy this code into {request?.app.name ?? 'the app'}:</p>
            <code className="authorize__code">{code}</code>
          </div>
        ) : request && user && (
          <div className="stack stack--md">
            <p className="authorize__lead">
              <strong>{request.app.website ? <a href={request.app.website} rel="noreferrer noopener" target="_blank">{request.app.name}</a> : request.app.name}</strong>
              {' '}wants to act as <strong>@{user?.username}</strong>.
            </p>
            <div className="stack stack--xs">
              <span className="field-hint">It will be able to</span>
              <ul className="authorize__scopes">
                {request.scopes.map(s => <li key={s.scope}>{s.description}</li>)}
              </ul>
            </div>
            <p className="field-hint">
              It can never change your password or email, see admin pages, or move or delete your account. You can revoke it in
              Settings at any time.
              {!request.outOfBand && <> You’ll be sent back to <span className="authorize__redirect">{request.redirectUri}</span>.</>}
            </p>
            <div className="row">
              <button className="btn btn--primary" type="button" disabled={busy} onClick={() => decide(true)}>Authorise</button>
              <button className="btn" type="button" disabled={busy} onClick={() => decide(false)}>Refuse</button>
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
