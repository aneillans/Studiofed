import { useAuth } from '../contexts/AuthContext';

// Shown while a saved session's account can't be loaded. AuthContext keeps trying; the button tries at once.
export function SessionNotice() {
  const { sessionPending, authFailed, authLoading, retryAuth, logout } = useAuth();
  if (!sessionPending || !authFailed) return null;
  return (
    <div className="session-notice" role="status">
      <span>Your account couldn’t be loaded. You’re still signed in, and this page will keep trying.</span>
      <span className="session-notice__actions">
        <button className="btn btn--sm" type="button" onClick={retryAuth}>
          {authLoading ? 'Trying…' : 'Try again'}
        </button>
        <button className="btn btn--ghost btn--sm" type="button" onClick={logout}>Sign out</button>
      </span>
    </div>
  );
}

// Stands in for a page that needs the account, until it has loaded.
export function AccountLoading() {
  return <p style={{ padding: '60px 24px', textAlign: 'center', color: 'var(--muted)' }}>Loading your account…</p>;
}
