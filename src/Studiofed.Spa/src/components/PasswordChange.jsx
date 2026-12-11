import { useState } from 'react';
import { getAuthBase, useAuth } from '../contexts/AuthContext';

// Change the password while signed in: the current one, then the new one twice.
export function PasswordChange() {
  const { token, user } = useAuth();
  const [form, setForm] = useState({ current: '', next: '', repeat: '' });
  const [state, setState] = useState({ busy: false, error: '', done: false });
  const set = key => e => setForm(f => ({ ...f, [key]: e.target.value }));

  async function submit(e) {
    e.preventDefault();
    if (form.next !== form.repeat) {
      setState({ busy: false, error: 'The new passwords don’t match.', done: false });
      return;
    }
    setState({ busy: true, error: '', done: false });
    try {
      const res = await fetch(`${getAuthBase()}/auth/change-password`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${token}` },
        body: JSON.stringify({ currentPassword: form.current, newPassword: form.next }),
      });
      if (!res.ok) {
        const data = await res.json().catch(() => null);
        throw new Error(data?.error || `Request failed (${res.status})`);
      }
      setForm({ current: '', next: '', repeat: '' });
      setState({ busy: false, error: '', done: true });
    } catch (err) {
      setState({ busy: false, error: err.message, done: false });
    }
  }

  return (
    <form className="stack stack--md" onSubmit={submit}>
      <span className="eyebrow">Password</span>
      {state.error && <div className="auth-error">{state.error}</div>}
      {state.done && <div className="auth-message">Password changed.</div>}
      {/* Lets password managers tell which account the new password is for. */}
      <input type="text" name="username" autoComplete="username" value={user?.username || ''} hidden readOnly />
      <div className="field">
        <label htmlFor="password-current">Current password</label>
        <input id="password-current" className="input" type="password" autoComplete="current-password" required value={form.current} onChange={set('current')} />
      </div>
      <div className="field">
        <label htmlFor="password-new">New password</label>
        <input id="password-new" className="input" type="password" autoComplete="new-password" required value={form.next} onChange={set('next')} />
      </div>
      <div className="field">
        <label htmlFor="password-repeat">New password again</label>
        <input id="password-repeat" className="input" type="password" autoComplete="new-password" required value={form.repeat} onChange={set('repeat')} />
      </div>
      <button className="btn" type="submit" disabled={state.busy}>{state.busy ? 'Changing…' : 'Change password'}</button>
    </form>
  );
}
