import { useEffect, useRef, useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { useAuth } from '../contexts/AuthContext';
import { confirmEmail, fetchApplication, replyToApplication } from '../api/registration';

function AuthCard({ children }) {
  return (
    <div className="auth-wrap">
      <div className="auth-card">
        <div className="auth-card__brand">
          <svg width="26" height="26" aria-hidden="true"><use href="#i-aperture" /></svg>
          <span className="auth-card__brand-word">Studiofed</span>
        </div>
        {children}
      </div>
    </div>
  );
}

// /confirm-email?token=…, from the confirmation email. Signs in when nothing else is outstanding.
export function ConfirmEmailPage() {
  const [params] = useSearchParams();
  const { startSession } = useAuth();
  const navigate = useNavigate();
  const [state, setState] = useState({ status: 'working' });
  const ran = useRef(false);

  useEffect(() => {
    // The token works once, so don't send it twice (React runs effects twice in development).
    if (ran.current) return;
    ran.current = true;
    confirmEmail(params.get('token') || '')
      .then(result => {
        if (result?.status === 'signed-in') {
          startSession(result.token, result.user);
          navigate('/feed', { replace: true });
        } else {
          setState({ status: 'pending' });
        }
      })
      .catch(err => setState({ status: 'error', error: err.message }));
  }, [params, startSession, navigate]);

  return (
    <AuthCard>
      {state.status === 'working' && <p className="signup-done__text">Confirming your email address…</p>}
      {state.status === 'pending' && (
        <div className="stack stack--sm">
          <h2 className="signup-done__title">Email confirmed</h2>
          <p className="signup-done__text">An admin will review your account next. You&apos;ll get an email when it&apos;s ready.</p>
        </div>
      )}
      {state.status === 'error' && (
        <div className="stack stack--sm">
          <div className="auth-error">{state.error}</div>
          <p className="signup-done__text">If you signed up a while ago the link may have expired; sign up again to get a new one.</p>
          <Link className="btn" to="/auth">Go to sign in</Link>
        </div>
      )}
    </AuthCard>
  );
}

// /join/reply?token=…, from an admin's question about an application (Pixelfed's "request more info").
export function ApplicationReplyPage() {
  const [params] = useSearchParams();
  const token = params.get('token') || '';
  const [thread, setThread] = useState(null);
  const [error, setError] = useState('');
  const [answer, setAnswer] = useState('');
  const [sent, setSent] = useState(false);
  const [submitting, setSubmitting] = useState(false);

  useEffect(() => {
    fetchApplication(token).then(setThread).catch(err => setError(err.message));
  }, [token]);

  async function submit(e) {
    e.preventDefault();
    setSubmitting(true);
    setError('');
    try {
      await replyToApplication(token, answer);
      setSent(true);
    } catch (err) {
      setError(err.message);
    } finally {
      setSubmitting(false);
    }
  }

  return (
    <AuthCard>
      {error && <div className="auth-error">{error}</div>}
      {!thread && !error && <p className="signup-done__text">Loading…</p>}
      {thread && (
        <div className="stack stack--sm">
          <h2 className="signup-done__title">Your application, @{thread.username}</h2>
          <ul className="application-thread">
            {thread.messages.map(m => (
              <li key={m.createdUtc} className={m.fromAdmin ? 'is-admin' : ''}>
                <small>{m.fromAdmin ? 'From the admins' : 'You'} · {new Date(m.createdUtc).toLocaleString()}</small>
                {m.text}
              </li>
            ))}
          </ul>
          {sent ? (
            <p className="signup-done__text">Thanks. Your answer has gone to the admins; you&apos;ll get an email when they&apos;ve decided.</p>
          ) : thread.state === 'awaiting-info' ? (
            <form onSubmit={submit}>
              <div className="field">
                <label htmlFor="application-answer">Your answer</label>
                <textarea id="application-answer" className="input" rows={4} maxLength={1000} required value={answer} onChange={e => setAnswer(e.target.value)} />
              </div>
              <button className="btn btn--primary" type="submit" disabled={submitting} style={{ width: '100%', justifyContent: 'center' }}>
                {submitting ? 'Sending…' : 'Send answer'}
              </button>
            </form>
          ) : (
            <p className="signup-done__text">Nothing to answer right now. You&apos;ll get an email if the admins have another question.</p>
          )}
        </div>
      )}
    </AuthCard>
  );
}
