import { useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { useAuth } from '../contexts/AuthContext';
import { request } from '../api/request';
import { FormMessage } from './FormMessage';

// Deleting your own account: retype the username and give the password, as Mastodon asks.
export function AccountDeletion() {
  const { token, user, logout } = useAuth();
  const navigate = useNavigate();
  const [form, setForm] = useState({ username: '', password: '' });
  const [state, setState] = useState({ busy: false, error: '' });
  const set = key => e => setForm(f => ({ ...f, [key]: e.target.value }));
  const confirmed = form.username.trim().replace(/^@/, '').toLowerCase().split('@')[0] === (user?.username || '').toLowerCase();

  async function submit(e) {
    e.preventDefault();
    setState({ busy: true, error: '' });
    try {
      await request('/profile/delete', { method: 'POST', token, body: form });
      logout();
      navigate('/', { replace: true });
    } catch (err) {
      setState({ busy: false, error: err.message });
    }
  }

  return (
    <form className="stack stack--md account-deletion" onSubmit={submit}>
      <span className="eyebrow">Delete account</span>
      <p className="muted">
        This removes your posts, images, comments, likes and follows, and tells other servers your account is gone.
        It can’t be undone, and your username can’t be used again.
      </p>
      <FormMessage error={state.error} />
      <div className="field">
        <label htmlFor="delete-username">Type your username to confirm</label>
        <input id="delete-username" className="input" autoComplete="off" placeholder={user?.username} required value={form.username} onChange={set('username')} />
      </div>
      <div className="field">
        <label htmlFor="delete-password">Password</label>
        <input id="delete-password" className="input" type="password" autoComplete="current-password" required value={form.password} onChange={set('password')} />
      </div>
      <button className="btn btn--danger" type="submit" disabled={state.busy || !confirmed}>
        {state.busy ? 'Deleting…' : 'Delete my account'}
      </button>
    </form>
  );
}
