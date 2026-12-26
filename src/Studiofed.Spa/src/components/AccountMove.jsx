import { useCallback, useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { getAuthBase, useAuth } from '../contexts/AuthContext';
import { StaleNotice } from './StaleNotice';

async function call(token, path, options = {}) {
  const res = await fetch(`${getAuthBase()}${path}`, {
    ...options,
    headers: { Authorization: `Bearer ${token}`, ...(options.body ? { 'Content-Type': 'application/json' } : {}) },
  });
  if (res.status === 204) return null;
  const payload = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(payload.error || `Request failed (${res.status})`);
  return payload;
}

function LinkTo({ account }) {
  return account.profileUrl?.startsWith('/')
    ? <Link className="profile-inline-link" to={account.profileUrl}>{account.handle}</Link>
    : <a className="profile-inline-link" href={account.profileUrl} rel="noreferrer noopener" target="_blank">{account.handle}</a>;
}

// Moving between servers, as on Mastodon. Coming here: list the old account as an alias, then move from the old
// server. Leaving: list this account on the new one, then move here, which takes followers along.
export function AccountMove() {
  const { token, user, refreshUser } = useAuth();
  const [state, setState] = useState({ loading: true, aliases: [], movedTo: null, nextMoveUtc: null, followersLeft: 0 });
  const [alias, setAlias] = useState('');
  const [move, setMove] = useState({ handle: '', password: '' });
  const [status, setStatus] = useState({ busy: '', error: '', notice: '' });

  // A change was saved, but the details here are from before it.
  const [stale, setStale] = useState(false);

  const load = useCallback(async () => {
    const data = await call(token, '/profile/migration');
    setState({ loading: false, ...data });
    setStale(false);
  }, [token]);

  useEffect(() => {
    load().catch(err => setStatus(s => ({ ...s, error: err.message })));
  }, [load]);

  async function run(kind, action, notice) {
    setStatus({ busy: kind, error: '', notice: '' });
    try {
      await action();
      // The change is made by now, so a failure from here on doesn't undo the notice.
      await load().catch(() => setStale(true));
      await refreshUser();
      setStatus({ busy: '', error: '', notice });
      return true;
    } catch (err) {
      // A move can be made and still have left some followers behind. If that can't be seen now, the error says it.
      if (kind === 'move') {
        await load().catch(() => {});
        await refreshUser();
      }

      setStatus({ busy: '', error: err.message, notice: '' });
      return false;
    }
  }

  async function refresh() {
    setStatus(s => ({ ...s, busy: 'refresh' }));
    await load().catch(() => {});
    setStatus(s => ({ ...s, busy: '' }));
  }

  async function addAlias(e) {
    e.preventDefault();
    if (await run('alias', () => call(token, '/profile/aliases', { method: 'POST', body: JSON.stringify({ handle: alias }) }), 'Alias added.')) setAlias('');
  }

  async function submitMove(e) {
    e.preventDefault();
    if (await run('move', () => call(token, '/profile/move', { method: 'POST', body: JSON.stringify(move) }), 'Moved. Your followers are being told.')) {
      setMove({ handle: '', password: '' });
    }
  }

  async function finishMove(e) {
    e.preventDefault();
    const again = { handle: state.movedTo.uri, password: move.password };
    if (await run('move', () => call(token, '/profile/move', { method: 'POST', body: JSON.stringify(again) }), 'Everyone here who followed you has been moved.')) {
      setMove({ handle: '', password: '' });
    }
  }

  const passwordField = (
    <div className="field">
      <label htmlFor="move-password">Password</label>
      <input id="move-password" className="input" type="password" autoComplete="current-password" required value={move.password} onChange={e => setMove(m => ({ ...m, password: e.target.value }))} />
    </div>
  );

  const removeAlias = uri => run('alias', () => call(token, `/profile/aliases?uri=${encodeURIComponent(uri)}`, { method: 'DELETE' }), 'Alias removed.');
  const cancelMove = () => run('cancel', () => call(token, '/profile/move', { method: 'DELETE' }), 'Move cancelled. This account works again.');

  if (state.loading) return null;

  return (
    <section className="stack stack--md account-move" aria-label="Moving accounts">
      <span className="eyebrow">Moving accounts</span>
      {status.error && <div className="auth-error">{status.error}</div>}
      {status.notice && <div className="auth-message" role="status">{status.notice}</div>}
      {stale && <StaleNotice busy={Boolean(status.busy)} onRefresh={refresh} />}

      <div className="stack stack--sm">
        <strong>Moving here from another account</strong>
        <p className="muted">
          List your old account here first. Then, on your old server, move it to @{user?.username}. Your followers there
          will follow this account instead.
        </p>
        {state.aliases.length > 0 && (
          <ul className="account-move__list">
            {state.aliases.map(a => (
              <li key={a.uri} className="spread">
                <LinkTo account={a} />
                <button className="btn btn--sm" type="button" disabled={Boolean(status.busy)} onClick={() => removeAlias(a.uri)}>Remove</button>
              </li>
            ))}
          </ul>
        )}
        <form className="row account-move__form" onSubmit={addAlias}>
          <input className="input" aria-label="Old account" placeholder="@you@old.server" required value={alias} onChange={e => setAlias(e.target.value)} />
          <button className="btn" type="submit" disabled={Boolean(status.busy)}>{status.busy === 'alias' ? 'Adding…' : 'Add alias'}</button>
        </form>
      </div>

      <div className="stack stack--sm">
        <strong>Moving this account elsewhere</strong>
        {state.movedTo ? (
          <>
            <p>
              This account has moved to <LinkTo account={state.movedTo} />. It can’t post, follow or interact while it
              points there. Cancelling makes it usable again; followers who already moved stay with the new account.
            </p>
            {state.followersLeft > 0 && (
              <form className="stack stack--sm" onSubmit={finishMove}>
                <p>
                  {state.followersLeft === 1 ? '1 person here still follows' : `${state.followersLeft} people here still follow`} this
                  account, as they couldn’t be moved with it.
                </p>
                {passwordField}
                <div className="row">
                  <button className="btn btn--primary" type="submit" disabled={Boolean(status.busy)}>{status.busy === 'move' ? 'Moving…' : 'Move them too'}</button>
                </div>
              </form>
            )}
            <div className="row">
              <button className="btn" type="button" disabled={Boolean(status.busy)} onClick={cancelMove}>{status.busy === 'cancel' ? 'Cancelling…' : 'Cancel the move'}</button>
            </div>
          </>
        ) : state.nextMoveUtc ? (
          <p className="muted">You moved recently. You can move again after {new Date(state.nextMoveUtc).toLocaleDateString(undefined, { day: 'numeric', month: 'long', year: 'numeric' })}.</p>
        ) : (
          <>
            <p className="muted">
              First, on the new account, add this one (@{user?.username}) as an alias. Moving then tells your followers’
              servers to follow the new account, and makes this one read-only. Your posts stay here. You can only move
              once a month.
            </p>
            <form className="stack stack--sm" onSubmit={submitMove}>
              <div className="field">
                <label htmlFor="move-handle">New account</label>
                <input id="move-handle" className="input" placeholder="@you@new.server" required value={move.handle} onChange={e => setMove(m => ({ ...m, handle: e.target.value }))} />
              </div>
              {passwordField}
              <div className="row">
                <button className="btn btn--danger" type="submit" disabled={Boolean(status.busy)}>{status.busy === 'move' ? 'Moving…' : 'Move my followers'}</button>
              </div>
            </form>
          </>
        )}
      </div>
    </section>
  );
}
