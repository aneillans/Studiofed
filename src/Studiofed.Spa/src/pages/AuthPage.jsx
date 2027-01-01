import { useState } from 'react';
import { Link, Navigate, useNavigate, useParams } from 'react-router-dom';
import { useAuth, resolveMediaUrl } from '../contexts/AuthContext';
import { RegisterForm, ResendConfirmation } from '../components/RegisterForm';
import { smallAvatarUrl } from '../components/Avatar';
import { PolicyLinks } from '../components/PolicyLinks';
import { SiteCredits } from '../components/SiteCredits';
import { SecondFactorForm } from '../components/SecondFactorForm';
import { passkeySignIn, passkeysSupported } from '../api/twoFactor';
import { BrandMark } from '../components/BrandMark';
import { AccountLoading, SessionNotice } from '../components/SessionNotice';
import { useDocumentTitle } from '../hooks/useDocumentTitle';
import { FormMessage } from '../components/FormMessage';

export function AuthPage() {
  const { user, sessionPending, authFailed, login, startSession, forgotPassword, resetPassword } = useAuth();
  // /invite/:code opens the sign-up form with the invite filled in.
  const { code: inviteCode = '' } = useParams();
  const navigate = useNavigate();
  // ?next=/oauth/authorize?… : where to go after signing in. Only paths on this site, never another host.
  const [next] = useState(() => {
    const value = new URLSearchParams(window.location.search).get('next') || '';
    return value.startsWith('/') && !value.startsWith('//') && !value.startsWith('/\\') ? value : '';
  });

  // /auth?mode=register opens on the Register tab (the home page links there).
  // ?token=… is the link in a password reset email: open the reset form with it filled in.
  const [resetLinkToken] = useState(() => new URLSearchParams(window.location.search).get('token') || '');
  const [activeTab, setActiveTab] = useState(() => {
    if (resetLinkToken) return 'Reset password';
    return inviteCode || new URLSearchParams(window.location.search).get('mode') === 'register' ? 'Register' : 'Login';
  });
  useDocumentTitle(activeTab === 'Login' ? 'Sign in' : activeTab);
  const [error, setError] = useState('');
  // Why a sign-up can't sign in yet (email_unconfirmed, pending_approval, awaiting_info).
  const [errorCode, setErrorCode] = useState('');
  const [message, setMessage] = useState('');
  const [submitting, setSubmitting] = useState(false);

  // Login form
  const [loginForm, setLoginForm] = useState({ usernameOrEmail: '', password: '' });
  // After the right password for an account with two-factor sign-in: { challenge, methods, passkeyOptions }.
  const [secondFactor, setSecondFactor] = useState(null);

  // Forgot
  const [forgotEmail, setForgotEmail] = useState('');

  // Reset
  const [resetForm, setResetForm] = useState(() => ({ token: resetLinkToken, newPassword: '' }));

   // A reset link still opens the reset form when someone is signed in on this browser.
   if (user && activeTab !== 'Reset password') {
     if (next) return <Navigate to={next} replace />;
     return (
       <main className="auth-wrap">
         <h1 className="sr-only">Signed in</h1>
         <div className="auth-card">
           <div className="auth-card__brand">
             <BrandMark wordClassName="auth-card__brand-word" />
           </div>
           <div style={{ display: 'flex', alignItems: 'center', gap: '12px', marginBottom: '20px' }}>
             {user.iconUrl && (
               <img
                 src={resolveMediaUrl(smallAvatarUrl(user.iconUrl))}
                 alt={user.username}
                 className="avatar avatar--lg"
               />
             )}
             <div>
               <p style={{ color: 'var(--muted)', margin: 0, fontSize: '12px' }}>Signed in as</p>
               <p style={{ margin: 0, fontSize: '18px', fontWeight: 600 }}>@{user.username}</p>
             </div>
           </div>
           <Link className="btn btn--primary" to="/feed" replace style={{ width: '100%', justifyContent: 'center' }}>
             Open your feed
           </Link>
         </div>
       </main>
     );
   }

  // A saved session may still turn out to be good, which would replace a form someone had begun to fill in.
  if (sessionPending && activeTab !== 'Reset password') {
    return (
      <main className="auth-wrap">
        <h1 className="sr-only">Sign in</h1>
        <div className="auth-card">
          <div className="auth-card__brand">
            <BrandMark wordClassName="auth-card__brand-word" />
          </div>
          {authFailed ? <SessionNotice /> : <AccountLoading />}
        </div>
      </main>
    );
  }

  async function handleLogin(e) {
    e.preventDefault();
    setError(''); setErrorCode(''); setMessage(''); setSubmitting(true);
    try {
      await login(loginForm.usernameOrEmail, loginForm.password);
      navigate(next || '/feed', { replace: true });
    } catch (err) {
      if (err.secondFactor) {
        setSecondFactor(err.secondFactor);
      } else {
        setError(err.message);
        setErrorCode(err.code || '');
      }
    } finally {
      setSubmitting(false);
    }
  }

  function signedIn(token, signedInUser) {
    startSession(token, signedInUser);
    navigate(next || '/feed', { replace: true });
  }

  async function handlePasskey() {
    setError(''); setErrorCode(''); setMessage(''); setSubmitting(true);
    try {
      const { token, user: signedInUser } = await passkeySignIn();
      signedIn(token, signedInUser);
    } catch (err) {
      if (err.name !== 'NotAllowedError') setError(err.message);
    } finally {
      setSubmitting(false);
    }
  }

  async function handleForgot(e) {
    e.preventDefault();
    setError(''); setMessage(''); setSubmitting(true);
    try {
      const payload = await forgotPassword(forgotEmail);
      setMessage(payload.message || 'If your account exists, reset instructions were sent.');
      // Development servers can hand the token straight back: fill the reset form with it.
      if (payload.resetToken) {
        setResetForm(f => ({ ...f, token: payload.resetToken }));
        setActiveTab('Reset password');
      }
    } catch (err) {
      setError(err.message);
    } finally {
      setSubmitting(false);
    }
  }

  async function handleReset(e) {
    e.preventDefault();
    setError(''); setMessage(''); setSubmitting(true);
    try {
      const payload = await resetPassword(resetForm.token, resetForm.newPassword);
      setMessage(payload.message || 'Password reset successfully. You can now sign in.');
      setActiveTab('Login');
    } catch (err) {
      setError(err.message);
    } finally {
      setSubmitting(false);
    }
  }

  function switchTab(tab) {
    setActiveTab(tab);
    setError('');
    setErrorCode('');
    setMessage('');
    setSecondFactor(null);
  }

  return (
    <main className="auth-wrap">
      <h1 className="sr-only">{activeTab === 'Login' ? 'Sign in' : activeTab}</h1>
      <div className="auth-card">
        <div className="auth-card__brand">
          <BrandMark wordClassName="auth-card__brand-word" />
        </div>

        <div className="auth-tabs">
          <button
            className={activeTab === 'Login' ? 'is-active' : ''}
            type="button"
            onClick={() => switchTab('Login')}
          >
            Sign in
          </button>
          <button
            className={activeTab === 'Register' ? 'is-active' : ''}
            type="button"
            onClick={() => switchTab('Register')}
          >
            Register
          </button>
        </div>

        <FormMessage
          id="auth-message"
          notice={message}
          error={error && (
          <>
            {error}
            {errorCode === 'email_unconfirmed' && loginForm.usernameOrEmail.includes('@') && <ResendConfirmation email={loginForm.usernameOrEmail.trim()} />}
          </>
          )}
        />

        {/* Login */}
        {activeTab === 'Login' && secondFactor && (
          <SecondFactorForm prompt={secondFactor} onSignedIn={signedIn} onCancel={() => setSecondFactor(null)} />
        )}
        {activeTab === 'Login' && !secondFactor && (
          <form onSubmit={handleLogin}>
            <div className="field">
              <label htmlFor="login-id">Username or email</label>
              <input
                className="input"
                id="login-id"
                type="text"
                autoComplete="username"
                placeholder="you@example.com"
                value={loginForm.usernameOrEmail}
                onChange={e => setLoginForm(f => ({ ...f, usernameOrEmail: e.target.value }))}
                required
              />
            </div>
            <div className="field">
              <label htmlFor="login-pw">Password</label>
              <input
                className="input"
                id="login-pw"
                type="password"
                autoComplete="current-password"
                placeholder="••••••••"
                value={loginForm.password}
                onChange={e => setLoginForm(f => ({ ...f, password: e.target.value }))}
                required
              />
            </div>
            <button
              className="btn btn--primary"
              type="submit"
              disabled={submitting}
              style={{ width: '100%', justifyContent: 'center' }}
            >
              {submitting ? 'Signing in…' : 'Sign in'}
            </button>
            {passkeysSupported() && (
              <button
                className="btn"
                type="button"
                disabled={submitting}
                onClick={handlePasskey}
                style={{ width: '100%', justifyContent: 'center', marginTop: '10px' }}
              >
                Sign in with a passkey
              </button>
            )}
            <p className="auth-form-footer">
              Forgot your password?{' '}
              <button type="button" onClick={() => switchTab('Forgot password')}>
                Reset it
              </button>
            </p>
          </form>
        )}

        {/* Register */}
        {activeTab === 'Register' && <RegisterForm inviteCode={inviteCode} onSignIn={() => switchTab('Login')} />}

        {/* Forgot password */}
        {activeTab === 'Forgot password' && (
          <form onSubmit={handleForgot}>
            <p style={{ color: 'var(--muted)', fontSize: '14px', marginBottom: '20px' }}>
              Enter your username or email and we'll send password reset instructions.
            </p>
            <div className="field">
              <label htmlFor="forgot-id">Username or email</label>
              <input
                className="input"
                id="forgot-id"
                type="text"
                placeholder="you@example.com"
                value={forgotEmail}
                onChange={e => setForgotEmail(e.target.value)}
                required
              />
            </div>
            <button
              className="btn btn--primary"
              type="submit"
              disabled={submitting}
              style={{ width: '100%', justifyContent: 'center' }}
            >
              {submitting ? 'Sending…' : 'Send reset instructions'}
            </button>
            <p className="auth-form-footer">
              Already have a reset token?{' '}
              <button type="button" onClick={() => switchTab('Reset password')}>Enter it</button>
              {' · '}
              <button type="button" onClick={() => switchTab('Login')}>Back to sign in</button>
            </p>
          </form>
        )}

        {/* Reset password */}
        {activeTab === 'Reset password' && (
          <form onSubmit={handleReset}>
            <div className="field">
              <label htmlFor="reset-token">Reset token</label>
              <input
                className="input"
                id="reset-token"
                type="text"
                placeholder="Paste your reset token"
                value={resetForm.token}
                onChange={e => setResetForm(f => ({ ...f, token: e.target.value }))}
                required
              />
            </div>
            <div className="field">
              <label htmlFor="reset-pw">New password</label>
              <input
                className="input"
                id="reset-pw"
                type="password"
                autoComplete="new-password"
                placeholder="••••••••"
                value={resetForm.newPassword}
                onChange={e => setResetForm(f => ({ ...f, newPassword: e.target.value }))}
                required
              />
            </div>
            <button
              className="btn btn--primary"
              type="submit"
              disabled={submitting}
              style={{ width: '100%', justifyContent: 'center' }}
            >
              {submitting ? 'Resetting…' : 'Reset password'}
            </button>
            <p className="auth-form-footer">
              <button type="button" onClick={() => switchTab('Login')}>Back to sign in</button>
            </p>
          </form>
        )}
        <PolicyLinks className="auth-card__policies" />
        <SiteCredits className="auth-card__credits" />
      </div>
    </main>
  );
}


