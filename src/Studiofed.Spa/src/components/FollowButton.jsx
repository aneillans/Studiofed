import { useState } from 'react';
import { followAccount, unfollowAccount } from '../api/follows';

const LABELS = { none: 'Follow', pending: 'Requested', following: 'Following' };

// Follow / Requested / Following. Clicking Requested withdraws the request; clicking Following unfollows.
// `onChange` gets the new state ('none', 'pending' or 'following').
export function FollowButton({ token, handle, state = 'none', onChange, size }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [hover, setHover] = useState(false);

  async function toggle() {
    setBusy(true);
    setError('');
    try {
      const result = state === 'none' ? await followAccount(token, handle) : await unfollowAccount(token, handle);
      onChange?.(result.state || 'none');
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  const label = state === 'following' && hover ? 'Unfollow' : state === 'pending' && hover ? 'Withdraw' : LABELS[state] || 'Follow';
  const className = `btn${state === 'none' ? ' btn--primary' : ''}${size ? ` btn--${size}` : ''}${state !== 'none' ? ' follow-btn--on' : ''}`;

  return (
    <span className="follow-btn">
      <button
        className={className}
        type="button"
        disabled={busy}
        aria-pressed={state !== 'none'}
        onMouseEnter={() => setHover(true)}
        onMouseLeave={() => setHover(false)}
        onFocus={() => setHover(true)}
        onBlur={() => setHover(false)}
        onClick={toggle}
      >
        {state === 'none' && <svg aria-hidden="true"><use href="#i-plus" /></svg>}
        {state === 'following' && !hover && <svg aria-hidden="true"><use href="#i-check" /></svg>}
        {label}
      </button>
      <span className="form-message" role="alert">{error && <span className="auth-error follow-btn__error">{error}</span>}</span>
    </span>
  );
}
