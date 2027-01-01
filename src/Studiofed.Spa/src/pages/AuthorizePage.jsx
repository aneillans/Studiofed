import { useEffect, useMemo, useState } from 'react';
import { Navigate, useLocation } from 'react-router-dom';
import { useAuth } from '../contexts/AuthContext';
import { decideAuthorization, describeAuthorization } from '../api/apps';
import '../styles/authorize-page.css';
import { BrandMark } from '../components/BrandMark';
import { SessionNotice } from '../components/SessionNotice';
import { useReloadOnRecovery } from '../hooks/useReloadOnRecovery';
import { useDocumentTitle } from '../hooks/useDocumentTitle';
import { FormMessage } from '../components/FormMessage';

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
  useDocumentTitle(request ? `Authorise ${request.app.name}` : 'Authorise an app');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [code, setCode] = useState('');

  const recovered = useReloadOnRecovery(Boolean(error) && !request);

  useEffect(() => {
    let mounted = true;
    describeAuthorization(location.search)
      .then(found => { if (mounted) { setRequest(found); setError(''); } })
      .catch(err => { if (mounted) setError(err.message); });
    return () => { mounted = false; };
  }, [location.search, recovered]);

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
    <main className="auth-wrap">
      <h1 className="sr-only">{request ? `Authorise ${request.app.name}` : 'Authorise an app'}</h1>
      <div className="auth-card authorize">
        <div className="auth-card__brand">
          <BrandMark wordClassName="auth-card__brand-word" />
        </div>
        <SessionNotice />
        <FormMessage error={error} />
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
    </main>
  );
}
