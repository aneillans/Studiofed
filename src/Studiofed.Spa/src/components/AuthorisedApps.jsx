import { useCallback, useEffect, useState } from 'react';
import { useAuth } from '../contexts/AuthContext';
import { createPersonalToken, listAuthorisedApps, listPersonalTokens, revokeApp, revokePersonalToken } from '../api/apps';

const dateFormat = { day: 'numeric', month: 'short', year: 'numeric' };
const formatDate = value => (value ? new Date(value).toLocaleDateString(undefined, dateFormat) : 'never');

// Settings → Apps: the apps that can act for this account, and personal tokens for its owner's own scripts,
// as Mastodon's Authorized apps and Development pages.
export function AuthorisedApps() {
  const { token } = useAuth();
  const [apps, setApps] = useState([]);
  const [tokens, setTokens] = useState([]);
  const [scopes, setScopes] = useState([]);
  const [form, setForm] = useState({ name: '', scopes: ['read'] });
  const [created, setCreated] = useState(null);
  const [status, setStatus] = useState({ busy: '', error: '' });

  const load = useCallback(async () => {
    const [authorised, personal] = await Promise.all([listAuthorisedApps(token), listPersonalTokens(token)]);
    setApps(authorised);
    setTokens(personal.tokens);
    setScopes(personal.scopes);
  }, [token]);

  useEffect(() => {
    load().catch(err => setStatus({ busy: '', error: err.message }));
  }, [load]);

  async function run(kind, action) {
    setStatus({ busy: kind, error: '' });
    try {
      const result = await action();
      await load();
      setStatus({ busy: '', error: '' });
      return result;
    } catch (err) {
      setStatus({ busy: '', error: err.message });
      return null;
    }
  }

  function toggleScope(scope) {
    setForm(f => ({ ...f, scopes: f.scopes.includes(scope) ? f.scopes.filter(s => s !== scope) : [...f.scopes, scope] }));
  }

  async function submit(e) {
    e.preventDefault();
    setCreated(null);
    const result = await run('create', () => createPersonalToken(token, form.name, form.scopes));
    if (result) {
      setCreated(result);
      setForm({ name: '', scopes: ['read'] });
    }
  }

  return (
    <section className="stack stack--md authorised-apps" aria-label="Apps">
      <span className="eyebrow">Apps</span>
      {status.error && <div className="auth-error">{status.error}</div>}

      <div className="stack stack--sm">
        <strong>Authorised apps</strong>
        {apps.length === 0 ? (
          <p className="muted">No apps can act for you. Apps you approve appear here, and you can stop them at any time.</p>
        ) : (
          <ul className="authorised-apps__list">
            {apps.map(app => (
              <li key={app.id} className="spread">
                <div className="stack stack--xs">
                  {app.website ? <a href={app.website} rel="noreferrer noopener" target="_blank">{app.name}</a> : <span>{app.name}</span>}
                  <span className="field-hint">{app.scopes.join(', ')} · approved {formatDate(app.authorisedUtc)} · last used {formatDate(app.lastUsedUtc)}</span>
                </div>
                <button className="btn btn--sm" type="button" disabled={Boolean(status.busy)} onClick={() => run('revoke', () => revokeApp(token, app.id))}>Revoke</button>
              </li>
            ))}
          </ul>
        )}
      </div>

      <div className="stack stack--sm">
        <strong>Personal tokens</strong>
        <p className="muted">
          For your own scripts. A token acts as you with the permissions you choose, and doesn’t expire until you revoke it.
          Keep it secret.
        </p>
        {created && (
          <div className="auth-message stack stack--xs" role="status">
            <span>Copy this token now. It won’t be shown again.</span>
            <code className="authorised-apps__token">{created.token}</code>
          </div>
        )}
        {tokens.length > 0 && (
          <ul className="authorised-apps__list">
            {tokens.map(t => (
              <li key={t.id} className="spread">
                <div className="stack stack--xs">
                  <span>{t.name}</span>
                  <span className="field-hint">{t.scopes.join(', ')} · made {formatDate(t.createdUtc)} · last used {formatDate(t.lastUsedUtc)}</span>
                </div>
                <button className="btn btn--sm" type="button" disabled={Boolean(status.busy)} onClick={() => run('revoke', async () => { await revokePersonalToken(token, t.id); if (created?.id === t.id) setCreated(null); })}>Revoke</button>
              </li>
            ))}
          </ul>
        )}
        <form className="stack stack--sm" onSubmit={submit}>
          <div className="field">
            <label htmlFor="token-name">Token name</label>
            <input id="token-name" className="input" maxLength={100} placeholder="Lightroom export script" required value={form.name} onChange={e => setForm(f => ({ ...f, name: e.target.value }))} />
          </div>
          <fieldset className="authorised-apps__scopes">
            <legend className="field-hint">Permissions</legend>
            {scopes.map(s => (
              <label key={s.scope} className="admin-check">
                <input type="checkbox" checked={form.scopes.includes(s.scope)} onChange={() => toggleScope(s.scope)} />
                <span><code>{s.scope}</code> {s.description}</span>
              </label>
            ))}
          </fieldset>
          <div className="row">
            <button className="btn" type="submit" disabled={Boolean(status.busy) || form.scopes.length === 0}>{status.busy === 'create' ? 'Making…' : 'Make token'}</button>
          </div>
        </form>
      </div>
    </section>
  );
}
