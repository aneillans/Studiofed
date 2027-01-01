import { useEffect, useRef, useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { useAuth } from '../contexts/AuthContext';
import { confirmEmail, fetchApplication, replyToApplication } from '../api/registration';
import { confirmNewEmail } from '../api/email';
import { BrandMark } from '../components/BrandMark';
import { formatDate } from '../utils/dates';
import { useDocumentTitle } from '../hooks/useDocumentTitle';
import { FormMessage } from '../components/FormMessage';

function AuthCard({ title, children }) {
  useDocumentTitle(title);
  return (
    <main className="auth-wrap">
      <h1 className="sr-only">{title}</h1>
      <div className="auth-card">
        <div className="auth-card__brand">
          <BrandMark wordClassName="auth-card__brand-word" />
        </div>
        {children}
      </div>
    </main>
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
    <AuthCard title="Confirm your email">
      <div role="status">
        {state.status === 'working' && <p className="signup-done__text">Confirming your email address…</p>}
        {state.status === 'pending' && (
          <div className="stack stack--sm">
            <h2 className="signup-done__title">Email confirmed</h2>
            <p className="signup-done__text">An admin will review your account next. You&apos;ll get an email when it&apos;s ready.</p>
          </div>
        )}
      </div>
      <FormMessage error={state.error} />
      {state.status === 'error' && (
        <div className="stack stack--sm">
          <p className="signup-done__text">If you signed up a while ago the link may have expired; sign up again to get a new one.</p>
          <Link className="btn" to="/auth">Go to sign in</Link>
        </div>
      )}
    </AuthCard>
  );
}

// /confirm-new-email?token=…, from the email sent when an account changes its address. Works signed out.
export function ConfirmNewEmailPage() {
  const [params] = useSearchParams();
  const [state, setState] = useState({ status: 'working' });
  const ran = useRef(false);

  useEffect(() => {
    // The token works once, as above.
    if (ran.current) return;
    ran.current = true;
    confirmNewEmail(params.get('token') || '')
      .then(() => setState({ status: 'done' }))
      .catch(err => setState({ status: 'error', error: err.message }));
  }, [params]);

  return (
    <AuthCard title="Confirm your new email">
      <div role="status">
        {state.status === 'working' && <p className="signup-done__text">Confirming your email address…</p>}
        {state.status === 'done' && (
          <div className="stack stack--sm">
            <h2 className="signup-done__title">Email address changed</h2>
            <p className="signup-done__text">Use it to sign in from now on.</p>
            <Link className="btn" to="/feed">Go to Studiofed</Link>
          </div>
        )}
      </div>
      <FormMessage error={state.error} />
      {state.status === 'error' && (
        <div className="stack stack--sm">
          <p className="signup-done__text">You can ask for a new link in Settings.</p>
          <Link className="btn" to="/profile?tab=settings">Go to Settings</Link>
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
    <AuthCard title="Your application">
      <FormMessage error={error} />
      {!thread && !error && <p className="signup-done__text">Loading…</p>}
      {thread && (
        <div className="stack stack--sm">
          <h2 className="signup-done__title">Your application, @{thread.username}</h2>
          <ul className="application-thread">
            {thread.messages.map(m => (
              <li key={m.createdUtc} className={m.fromAdmin ? 'is-admin' : ''}>
                <small>{m.fromAdmin ? 'From the admins' : 'You'} · {formatDate(m.createdUtc)}</small>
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
