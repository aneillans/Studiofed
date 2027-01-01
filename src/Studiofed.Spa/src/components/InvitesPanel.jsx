import { useCallback, useEffect, useState } from 'react';
import { useAuth } from '../contexts/AuthContext';
import { createInvite, expireInvite, fetchInvites } from '../api/registration';
import { formatDate } from '../utils/dates';
import { FormMessage } from './FormMessage';

// Mastodon's choices for an invite's uses and lifetime.
const MAX_USES = [['', 'No limit'], ['1', '1 use'], ['5', '5 uses'], ['10', '10 uses'], ['25', '25 uses'], ['50', '50 uses'], ['100', '100 uses']];
const EXPIRY = [['', 'Never'], ['30', '30 minutes'], ['60', '1 hour'], ['360', '6 hours'], ['720', '12 hours'], ['1440', '1 day'], ['10080', '1 week']];

function describe(invite) {
  const uses = invite.maxUses ? `${invite.uses} of ${invite.maxUses} used` : `${invite.uses} used`;
  if (!invite.usable) return `${uses} · expired`;
  return invite.expiresUtc ? `${uses} · expires ${formatDate(invite.expiresUtc)}` : uses;
}

// Invite links people can sign up with, even while registration is closed. Hidden when the server doesn't let
// this person invite and they have no old invites to see.
export function InvitesPanel() {
  const { token } = useAuth();
  const [data, setData] = useState(null);
  const [form, setForm] = useState({ maxUses: '1', expiresInMinutes: '10080', autoFollow: false, comment: '' });
  const [error, setError] = useState('');
  const [copied, setCopied] = useState('');
  const [busy, setBusy] = useState(false);

  const load = useCallback(() => fetchInvites(token).then(setData).catch(err => setError(err.message)), [token]);
  useEffect(() => { load(); }, [load]);

  if (!data || (!data.canInvite && data.invites.length === 0)) return null;

  async function create(e) {
    e.preventDefault();
    setBusy(true);
    setError('');
    try {
      await createInvite(token, {
        maxUses: form.maxUses ? Number(form.maxUses) : null,
        expiresInMinutes: form.expiresInMinutes ? Number(form.expiresInMinutes) : null,
        autoFollow: form.autoFollow,
        comment: form.comment || null,
      });
      setForm(f => ({ ...f, comment: '' }));
      await load();
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  async function expire(id) {
    try {
      await expireInvite(token, id);
      await load();
    } catch (err) {
      setError(err.message);
    }
  }

  async function copy(invite) {
    try {
      await navigator.clipboard.writeText(invite.url);
      setCopied(invite.id);
      setTimeout(() => setCopied(''), 2000);
    } catch {
      setError('Couldn’t copy: select the link and copy it yourself.');
    }
  }

  return (
    <div className="stack stack--md invites-panel">
      <span className="eyebrow">Invites</span>
      <span className="field-hint">Anyone with one of your links can sign up, even while registration is closed.</span>
      <FormMessage error={error} />
      {data.canInvite && (
        <form className="invites-form" onSubmit={create}>
          <div className="field">
            <label htmlFor="invite-uses">Uses</label>
            <select id="invite-uses" className="input" value={form.maxUses} onChange={e => setForm(f => ({ ...f, maxUses: e.target.value }))}>
              {MAX_USES.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </select>
          </div>
          <div className="field">
            <label htmlFor="invite-expiry">Expires after</label>
            <select id="invite-expiry" className="input" value={form.expiresInMinutes} onChange={e => setForm(f => ({ ...f, expiresInMinutes: e.target.value }))}>
              {EXPIRY.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </select>
          </div>
          <div className="field invites-form__note">
            <label htmlFor="invite-note">Note <span style={{ color: 'var(--faint)', textTransform: 'none', letterSpacing: 0 }}>(only you see it)</span></label>
            <input id="invite-note" className="input" maxLength={420} value={form.comment} onChange={e => setForm(f => ({ ...f, comment: e.target.value }))} />
          </div>
          <label className="profile-toggle invites-form__follow">
            <input type="checkbox" checked={form.autoFollow} onChange={e => setForm(f => ({ ...f, autoFollow: e.target.checked }))} />
            <span>
              <strong>They follow me</strong>
              <span className="field-hint">People who join with this link follow you.</span>
            </span>
          </label>
          <button className="btn" type="submit" disabled={busy}>{busy ? 'Making…' : 'Make invite link'}</button>
        </form>
      )}
      {data.invites.length > 0 && (
        <ul className="invites-list">
          {data.invites.map(invite => (
            <li key={invite.id} className={invite.usable ? '' : 'is-expired'}>
              <div className="invites-list__main">
                <code>{invite.url}</code>
                <span className="field-hint">
                  {describe(invite)}
                  {invite.autoFollow ? ' · they follow you' : ''}
                  {invite.comment ? ` · ${invite.comment}` : ''}
                </span>
              </div>
              {invite.usable && (
                <div className="invites-list__actions">
                  <button className="btn btn--sm" type="button" onClick={() => copy(invite)}>{copied === invite.id ? 'Copied' : 'Copy'}</button>
                  <button className="btn btn--sm" type="button" onClick={() => expire(invite.id)}>Expire</button>
                </div>
              )}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
