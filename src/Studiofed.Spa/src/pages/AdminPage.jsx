import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { getAuthBase, resolveMediaUrl, useAuth } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { fetchPolicyPage, POLICY_PAGES } from '../api/policies';
import { removeLogo, saveBranding, uploadLogo } from '../api/branding';
import { ConfirmDialog } from '../components/ConfirmDialog';
import { DomainBlockImport } from '../components/DomainBlockImport';
import { AccountLoading } from '../components/SessionNotice';
import '../styles/admin-page.css';

const TABS = ['Overview', 'Users', 'Sign-ups', 'Follow requests', 'Moderation', 'Federation', 'Rules & policies', 'Announcements', 'Branding', 'Emoji'];
// Moderators see these; the rest are for admins (see the README's "User roles").
const MODERATOR_TABS = ['Overview', 'Users', 'Sign-ups', 'Moderation'];
const ROLES = ['User', 'Moderator', 'Admin'];
// Domain block severities, as on Mastodon (whose "silence" its admin pages call "limit").
const SEVERITIES = [
  { value: 'suspend', label: 'Suspend', hint: 'Refuse everything from the server, end follows both ways and remove what is kept from it. Can’t be undone.' },
  { value: 'silence', label: 'Limit', hint: 'Keep it out of public timelines, and make its follows need approval. Followers still see its posts.' },
  { value: 'noop', label: 'None', hint: 'Neither; use with reject media or reject reports.' },
];
const SEVERITY_LABELS = Object.fromEntries(SEVERITIES.map(s => [s.value, s.label]));
const EMPTY_BLOCK = { domain: '', severity: 'silence', reason: '', publicComment: '', rejectMedia: false, rejectReports: false, obfuscate: false };
// The home page's intro (Branding.LandingModes on the API).
const LANDINGS = [
  { value: 'default', label: 'The standard intro' },
  { value: 'custom', label: 'My own headline and text' },
  { value: 'wall', label: 'No intro: just a wall of recent public photos' },
];

function formatDate(value) {
  return value ? new Date(value).toLocaleString() : '';
}

// "12s ago", "in 5m": short enough for a table cell; the full time is in the cell's title.
function timeAgo(value) {
  if (!value) return '';
  const seconds = Math.round((new Date(value).getTime() - Date.now()) / 1000);
  const abs = Math.abs(seconds);
  const [n, unit] = abs < 60 ? [abs, 's'] : abs < 3600 ? [Math.floor(abs / 60), 'm'] : abs < 86400 ? [Math.floor(abs / 3600), 'h'] : [Math.floor(abs / 86400), 'd'];
  return seconds > 0 ? `in ${n}${unit}` : `${n}${unit} ago`;
}

function When({ value }) {
  return value ? <time dateTime={value} title={formatDate(value)}>{timeAgo(value)}</time> : null;
}

// Ops endpoints accept an admin's bearer token, so no separate ops token is needed in the browser.
function useOps() {
  const { token } = useAuth();
  const opsBase = useMemo(() => `${getAuthBase()}/ops`, []);

  // body is sent as JSON, or as it is when it's a form (FormData, for uploads).
  return useCallback(async (path, { method = 'GET', body } = {}) => {
    const json = body !== undefined && !(body instanceof FormData);
    const res = await fetch(`${opsBase}${path}`, {
      method,
      headers: {
        Authorization: `Bearer ${token}`,
        ...(json ? { 'Content-Type': 'application/json' } : {}),
      },
      body: json ? JSON.stringify(body) : body,
    });
    const text = await res.text();
    const data = text ? JSON.parse(text) : null;
    if (!res.ok) {
      throw new Error(data?.error || data?.message || data?.detail || data?.title || `Request failed (${res.status})`);
    }
    return data;
  }, [opsBase, token]);
}

// Loads a list on mount (and whenever refreshKey changes) and exposes reload plus a shared error/notice channel.
// A null path loads nothing.
function useOpsList(path, refreshKey = 0) {
  const ops = useOps();
  const [rows, setRows] = useState(null);
  const [error, setError] = useState('');

  const reload = useCallback(async () => {
    if (!path) return;
    try {
      setRows(await ops(path));
      setError('');
    } catch (err) {
      setError(err.message);
    }
  }, [ops, path]);

  useEffect(() => { reload(); }, [reload, refreshKey]);

  return { rows, error, setError, reload };
}

function Section({ title, error, children, actions }) {
  return (
    <section className="ops-card admin-section">
      <div className="admin-toolbar">
        <h2>{title}</h2>
        {actions}
      </div>
      {error && <div className="auth-error">{error}</div>}
      {children}
    </section>
  );
}

function Table({ columns, rows, empty, renderRow }) {
  if (rows === null) return <p className="admin-empty">Loading…</p>;
  if (rows.length === 0) return <p className="admin-empty">{empty}</p>;
  return (
    <div className="admin-table-wrap">
      <table className="admin-table">
        <thead>
          <tr>{columns.map(c => <th key={c}>{c}</th>)}</tr>
        </thead>
        <tbody>{rows.map(renderRow)}</tbody>
      </table>
    </div>
  );
}

// Who was reported, and links to the photos and comments the report names.
function ReportTarget({ report }) {
  return (
    <>
      {report.targetActorId && <div>{report.targetActorId}</div>}
      {(report.posts ?? []).map((p, i) => (
        <div key={p.id}>
          {p.found ? <Link to={`/photo/${p.id}`}>Photo {i + 1}</Link> : `Photo ${i + 1} (no longer available)`}
        </div>
      ))}
      {(report.comments ?? []).map((c, i) => (
        <div key={c.id}>
          {c.found
            ? <Link to={c.postId ? `/photo/${c.postId}` : `/remote/${c.remotePostId}`}>Comment {i + 1}</Link>
            : `Comment ${i + 1} (no longer available)`}
          {c.content && `: “${c.content.length > 200 ? `${c.content.slice(0, 200)}…` : c.content}”`}
        </div>
      ))}
    </>
  );
}

function Overview() {
  const ops = useOps();
  const [health, setHealth] = useState(null);
  const [summary, setSummary] = useState(null);
  const [error, setError] = useState('');
  const [stats, setStats] = useState(null);
  const [statsError, setStatsError] = useState('');

  useEffect(() => {
    let mounted = true;
    async function load() {
      try {
        const res = await fetch(`${getAuthBase()}/health/ready`);
        if (mounted) setHealth(await res.json());
      } catch {
        if (mounted) setHealth({ status: 'unreachable', checks: [] });
      }
      ops('/stats')
        .then(data => { if (mounted) setStats(data); })
        .catch(err => { if (mounted) setStatsError(err.message); });
      try {
        const data = await ops('/federation/summary');
        if (mounted) setSummary(data);
      } catch (err) {
        if (mounted) setError(err.message);
      }
    }
    load();
    return () => { mounted = false; };
  }, [ops]);

  return (
    <>
      <div className="admin-columns">
        <Section title="System health" error="">
          {!health && <p className="admin-empty">Checking…</p>}
          {health && (
            <>
              <p className="muted">Overall: <strong>{health.status}</strong></p>
              <ul className="admin-health">
                {health.checks.map(c => (
                  <li key={c.name}>
                    <span className={`admin-dot admin-dot--${c.status}`} aria-hidden="true" />
                    <span>{c.name}</span>
                    <span className="muted">{c.status}, {c.durationMs} ms</span>
                  </li>
                ))}
              </ul>
            </>
          )}
        </Section>

        <Section title="Instance statistics" error={statsError}>
          {!stats && !statsError && <p className="admin-empty">Loading…</p>}
          {stats && <InstanceStats stats={stats} />}
        </Section>
      </div>

      <Section title="Federation delivery" error={error}>
        {summary && <FederationStats summary={summary} />}
      </Section>
    </>
  );
}

const USER_STATES = { active: 'Active', suspended: 'Suspended', deleted: 'Deleted' };
const EMPTY_FILTER = { search: '', state: '', role: '' };

// The accounts matching a filter, a page at a time. An answer to an earlier filter that arrives late is dropped.
function useUserList(filter) {
  const ops = useOps();
  const [rows, setRows] = useState(null);
  const [next, setNext] = useState(null);
  const [error, setError] = useState('');
  const [loadingMore, setLoadingMore] = useState(false);
  const latest = useRef(0);

  const load = useCallback(async cursor => {
    const request = ++latest.current;
    const query = new URLSearchParams(Object.entries({ ...filter, cursor: cursor ?? '', limit: '100' }).filter(([, value]) => value));
    setLoadingMore(Boolean(cursor));
    // The old filter's next page isn't this one's.
    if (!cursor) setNext(null);
    try {
      const page = await ops(`/users?${query}`);
      if (request !== latest.current) return;
      setRows(current => (cursor ? [...(current ?? []), ...page.items] : page.items));
      setNext(page.next);
      setError('');
    } catch (err) {
      if (request !== latest.current) return;
      if (!cursor) setRows(null);
      setError(err.message);
    } finally {
      if (request === latest.current) setLoadingMore(false);
    }
  }, [ops, filter]);

  useEffect(() => { load(); }, [load]);

  // What an action changed, so the list keeps its place.
  const change = (id, changes) => setRows(current => current?.map(u => (u.id === id ? { ...u, ...changes } : u)) ?? null);

  return { rows, error, hasMore: next !== null, loadingMore, loadMore: () => load(next), reload: () => load(), change };
}

// A role is only saved with the button, so an arrow key or a slip on the menu changes nothing.
function RolePicker({ user, onSave }) {
  const [role, setRole] = useState(user.role);
  return (
    <div className="admin-actions">
      <select className="input admin-role" aria-label={`Role of @${user.username}`} value={role} onChange={e => setRole(e.target.value)}>
        {ROLES.map(r => <option key={r} value={r}>{r}</option>)}
      </select>
      {role !== user.role && (
        <button className="btn btn--sm btn--primary" type="button" aria-label={`Save the role of @${user.username}`} onClick={() => onSave(role)}>Save</button>
      )}
    </div>
  );
}

function Users() {
  const ops = useOps();
  const { user: me } = useAuth();
  const isAdmin = me?.isAdmin;
  const [filter, setFilter] = useState(EMPTY_FILTER);
  const [search, setSearch] = useState('');
  const users = useUserList(filter);
  const [notice, setNotice] = useState('');
  const [createError, setCreateError] = useState('');
  const [deletingId, setDeletingId] = useState(null);
  const [confirming, setConfirming] = useState(null);
  const [action, setAction] = useState({ notice: '', error: '' });

  // Searches once typing pauses.
  useEffect(() => {
    const timer = setTimeout(() => setFilter(f => (f.search === search.trim() ? f : { ...f, search: search.trim() })), 300);
    return () => clearTimeout(timer);
  }, [search]);

  // Suspend, unsuspend or delete; suspending asks first, and deleting asks for a second click.
  async function act(u, verb) {
    setConfirming(null);
    setAction({ notice: '', error: '' });
    try {
      if (verb === 'delete') {
        await ops(`/users/${u.id}`, { method: 'DELETE' });
        users.change(u.id, { state: 'deleted' });
        setAction({ notice: `Deleted @${u.username}. Their posts and images are being removed.`, error: '' });
      } else {
        await ops(`/users/${u.id}/${verb}`, { method: 'POST' });
        users.change(u.id, verb === 'suspend' ? { state: 'suspended', suspendedUtc: new Date().toISOString() } : { state: 'active', suspendedUtc: null });
        setAction({ notice: verb === 'suspend' ? `Suspended @${u.username}.` : `Lifted the suspension of @${u.username}.`, error: '' });
      }
      setDeletingId(null);
    } catch (err) {
      setAction({ notice: '', error: err.message });
    }
  }
  async function changeRole(u, role) {
    setConfirming(null);
    setAction({ notice: '', error: '' });
    try {
      await ops(`/users/${u.id}/role`, { method: 'POST', body: { role } });
      users.change(u.id, { role, isAdmin: role === 'Admin' });
      setAction({ notice: `@${u.username} is now ${role === 'Admin' ? 'an' : 'a'} ${role.toLowerCase()}.`, error: '' });
    } catch (err) {
      setAction({ notice: '', error: err.message });
    }
  }

  const [form, setForm] = useState({ username: '', displayName: '', email: '', password: '', role: 'User', autoApproveFollows: true });

  const set = key => e => setForm(f => ({ ...f, [key]: e.target.type === 'checkbox' ? e.target.checked : e.target.value }));

  async function create(e) {
    e.preventDefault();
    setNotice('');
    try {
      await ops('/users', { method: 'POST', body: { ...form, summary: '' } });
      setNotice(`Created @${form.username}.`);
      setForm({ username: '', displayName: '', email: '', password: '', role: 'User', autoApproveFollows: true });
      setCreateError('');
      users.reload();
    } catch (err) {
      setCreateError(err.message);
    }
  }

  return (
    <>
      {isAdmin && (
      <Section title="Create user" error={createError}>
        {notice && <div className="auth-message">{notice}</div>}
        <form className="admin-form" onSubmit={create}>
          <div className="field">
            <label htmlFor="new-username">Username</label>
            <input id="new-username" className="input" required value={form.username} onChange={set('username')} />
          </div>
          <div className="field">
            <label htmlFor="new-display">Display name</label>
            <input id="new-display" className="input" value={form.displayName} onChange={set('displayName')} />
          </div>
          <div className="field">
            <label htmlFor="new-email">Email</label>
            <input id="new-email" className="input" type="email" value={form.email} onChange={set('email')} />
          </div>
          <div className="field">
            <label htmlFor="new-password">Password</label>
            <input id="new-password" className="input" type="password" autoComplete="new-password" value={form.password} onChange={set('password')} />
          </div>
          <div className="field">
            <label htmlFor="new-role">Role</label>
            <select id="new-role" className="input" value={form.role} onChange={set('role')}>
              {ROLES.map(r => <option key={r} value={r}>{r}</option>)}
            </select>
          </div>
          <label className="admin-check"><input type="checkbox" checked={form.autoApproveFollows} onChange={set('autoApproveFollows')} /> Auto-approve follows</label>
          <button className="btn btn--primary" type="submit">Create user</button>
        </form>
      </Section>
      )}

      <Section title="Users" error={action.error || users.error}>
        {action.notice && <div className="auth-message">{action.notice}</div>}
        <p className="muted">
          Suspended accounts can’t sign in and nothing they posted shows. They’re deleted after 30 days
          (<code>Accounts:SuspendedDeletionDays</code>) unless the suspension is lifted first.
        </p>
        <div className="admin-filters admin-user-filters" role="search">
          <label className="sr-only" htmlFor="user-search">Find an account</label>
          <input id="user-search" className="input" type="search" placeholder={isAdmin ? 'Find by name or email' : 'Find by name'} value={search} onChange={e => setSearch(e.target.value)} />
          <label className="admin-filter" htmlFor="user-state">
            <span className="muted">State</span>
            <select id="user-state" className="input input--sm" value={filter.state} onChange={e => setFilter(f => ({ ...f, state: e.target.value }))}>
              <option value="">Active and suspended</option>
              {Object.entries(USER_STATES).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </select>
          </label>
          <label className="admin-filter" htmlFor="user-role">
            <span className="muted">Role</span>
            <select id="user-role" className="input input--sm" value={filter.role} onChange={e => setFilter(f => ({ ...f, role: e.target.value }))}>
              <option value="">Any</option>
              {ROLES.map(r => <option key={r} value={r}>{r}</option>)}
            </select>
          </label>
        </div>
        <Table
          columns={['Username', 'Display name', 'Role', 'State', 'Created', '']}
          rows={users.error && !users.rows ? [] : users.rows}
          empty={users.error ? 'Couldn’t load the accounts.' : filter.search || filter.state || filter.role ? 'No accounts match.' : 'No users.'}
          renderRow={u => (
            <tr key={u.id} className={u.state === 'deleted' ? 'admin-row--muted' : undefined}>
              <td>@{u.username}</td>
              <td>{u.displayName}</td>
              <td>
                {isAdmin && u.id !== me?.id && u.state !== 'deleted' ? (
                  <RolePicker key={u.role} user={u} onSave={role => (role === 'Admin' ? setConfirming({ user: u, role }) : changeRole(u, role))} />
                ) : u.role}
              </td>
              <td title={u.suspendedUtc ? `Suspended ${formatDate(u.suspendedUtc)}` : undefined}>{USER_STATES[u.state] || u.state}</td>
              <td>{formatDate(u.createdUtc)}</td>
              <td>
                <div className="admin-actions">
                  {u.id !== me?.id && u.state === 'active' && (isAdmin || u.role === 'User') && (
                    <button className="btn btn--sm" type="button" onClick={() => setConfirming({ user: u })}>Suspend</button>
                  )}
                  {u.state === 'suspended' && (isAdmin || u.role === 'User') && (
                    <button className="btn btn--sm" type="button" onClick={() => act(u, 'unsuspend')}>Unsuspend</button>
                  )}
                  {isAdmin && u.id !== me?.id && u.state !== 'deleted' && (deletingId === u.id ? (
                    <>
                      <button className="btn btn--sm btn--danger" type="button" onClick={() => act(u, 'delete')}>Delete for good</button>
                      <button className="btn btn--sm" type="button" onClick={() => setDeletingId(null)}>Cancel</button>
                    </>
                  ) : (
                    <button className="btn btn--sm" type="button" onClick={() => setDeletingId(u.id)}>Delete</button>
                  ))}
                </div>
              </td>
            </tr>
          )}
        />
        {users.hasMore && (
          <button className="btn admin-more" type="button" disabled={users.loadingMore} onClick={users.loadMore}>{users.loadingMore ? 'Loading…' : 'Load more'}</button>
        )}
      </Section>

      {confirming && (confirming.role ? (
        <ConfirmDialog
          title={`Make @${confirming.user.username} an admin?`}
          confirmLabel="Make admin"
          onConfirm={() => changeRole(confirming.user, confirming.role)}
          onCancel={() => setConfirming(null)}
        >
          <p>Admins can change every setting here, block servers, delete accounts and make or remove other admins.</p>
        </ConfirmDialog>
      ) : (
        <ConfirmDialog
          title={`Suspend @${confirming.user.username}?`}
          confirmLabel="Suspend account"
          onConfirm={() => act(confirming.user, 'suspend')}
          onCancel={() => setConfirming(null)}
        >
          <p>They’re signed out everywhere and can’t sign in, and nothing they posted shows. The account is deleted after 30 days, unless the server is set otherwise or the suspension is lifted first.</p>
        </ConfirmDialog>
      ))}
    </>
  );
}

const SIGN_UP_STATES = {
  unconfirmed: 'Email not confirmed',
  pending: 'Waiting for review',
  'awaiting-info': 'Waiting for their answer',
  approved: 'Approved, email not confirmed',
};

// Applications in progress, with Mastodon's approve/reject and Pixelfed's "ask a question".
function SignUps() {
  const ops = useOps();
  const { rows, error, setError, reload } = useOpsList('/sign-ups');
  const [open, setOpen] = useState(null);
  const [message, setMessage] = useState('');
  const [notify, setNotify] = useState(false);
  const [busy, setBusy] = useState(false);

  async function act(id, action, body) {
    setBusy(true);
    try {
      await ops(`/sign-ups/${id}/${action}`, { method: 'POST', body: body ?? {} });
      setOpen(null);
      setMessage('');
      setNotify(false);
      reload();
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  function toggle(id, mode) {
    setOpen(current => (current?.id === id && current.mode === mode ? null : { id, mode }));
    setMessage('');
    setNotify(mode === 'reject' ? false : notify);
  }

  return (
    <Section title="Sign-ups" error={error} actions={<button className="btn btn--sm" type="button" onClick={reload}>Refresh</button>}>
      {rows === null && <p className="admin-empty">Loading…</p>}
      {rows?.length === 0 && <p className="admin-empty">No applications waiting.</p>}
      {rows?.length > 0 && (
        <ul className="signup-list">
          {rows.map(r => (
            <li key={r.id} className="signup-card">
              <div className="signup-card__head">
                <strong>@{r.username}</strong>
                <span className="admin-wrap">{r.email}</span>
                <span className="signup-card__state">{SIGN_UP_STATES[r.state] ?? r.state}</span>
                <When value={r.createdUtc} />
              </div>
              {r.invitedBy && <p className="signup-card__meta">Invited by @{r.invitedBy}</p>}
              {r.reason && <p className="signup-card__reason">{r.reason}</p>}
              {r.messages.length > 0 && (
                <ul className="application-thread">
                  {r.messages.map(m => (
                    <li key={m.createdUtc} className={m.fromAdmin ? 'is-admin' : ''}>
                      <small>{m.fromAdmin ? `@${m.author || 'admin'}` : `@${r.username}`} · {formatDate(m.createdUtc)}</small>
                      {m.text}
                    </li>
                  ))}
                </ul>
              )}
              {r.needsApproval && (
                <div className="admin-actions">
                  <button className="btn btn--primary btn--sm" type="button" disabled={busy} onClick={() => act(r.id, 'approve')}>Approve</button>
                  {r.emailConfirmed && <button className="btn btn--sm" type="button" onClick={() => toggle(r.id, 'ask')}>Ask a question</button>}
                  <button className="btn btn--sm btn--danger" type="button" onClick={() => toggle(r.id, 'reject')}>Reject</button>
                </div>
              )}
              {!r.needsApproval && (
                <div className="admin-actions">
                  <button className="btn btn--sm btn--danger" type="button" onClick={() => toggle(r.id, 'reject')}>Delete</button>
                </div>
              )}
              {open?.id === r.id && (
                <form
                  className="signup-card__form"
                  onSubmit={e => {
                    e.preventDefault();
                    act(r.id, open.mode === 'ask' ? 'request-info' : 'reject', open.mode === 'ask' ? { message } : { message, notify });
                  }}
                >
                  <label className="field" htmlFor={`signup-message-${r.id}`}>
                    <span>{open.mode === 'ask' ? 'Question (emailed to them, with a link to answer)' : 'Message (optional)'}</span>
                    <textarea id={`signup-message-${r.id}`} className="input" rows={3} maxLength={1000} required={open.mode === 'ask'} value={message} onChange={e => setMessage(e.target.value)} />
                  </label>
                  {open.mode === 'reject' && r.emailConfirmed && (
                    <label className="admin-check">
                      <input type="checkbox" checked={notify} onChange={e => setNotify(e.target.checked)} /> Tell them by email
                    </label>
                  )}
                  <div className="admin-actions">
                    <button className={`btn btn--sm ${open.mode === 'ask' ? 'btn--primary' : 'btn--danger'}`} type="submit" disabled={busy}>
                      {open.mode === 'ask' ? 'Send question' : 'Reject and delete'}
                    </button>
                    <button className="btn btn--sm" type="button" onClick={() => setOpen(null)}>Cancel</button>
                  </div>
                </form>
              )}
            </li>
          ))}
        </ul>
      )}
    </Section>
  );
}

function FollowRequests() {
  const ops = useOps();
  const { rows, error, setError, reload } = useOpsList('/follows/pending?limit=200');

  async function decide(id, action) {
    try {
      await ops(`/follows/${id}/${action}`, { method: 'POST', body: {} });
      reload();
    } catch (err) {
      setError(err.message);
    }
  }

  return (
    <Section title="Pending follow requests" error={error}>
      <Table
        columns={['Local user', 'Remote actor', 'Requested', '']}
        rows={rows}
        empty="No pending follow requests."
        renderRow={r => (
          <tr key={r.id}>
            <td>@{r.username}</td>
            <td className="admin-wrap">{r.remoteActorId}</td>
            <td>{formatDate(r.createdUtc)}</td>
            <td className="admin-actions">
              <button className="btn btn--primary btn--sm" type="button" onClick={() => decide(r.id, 'approve')}>Approve</button>
              <button className="btn btn--sm" type="button" onClick={() => decide(r.id, 'reject')}>Reject</button>
            </td>
          </tr>
        )}
      />
    </Section>
  );
}

// Server-wide domain blocks: one at a time, or a list imported in Mastodon's CSV format.
// Who sees the blocked servers on the about page, and their reasons (Mastodon's "show domain blocks" settings).
const VISIBILITIES = [
  { value: 'disabled', label: 'Nobody' },
  { value: 'users', label: 'Signed-in users' },
  { value: 'all', label: 'Everyone' },
];

function DomainBlockVisibility() {
  const ops = useOps();
  const [form, setForm] = useState(null);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');

  useEffect(() => {
    ops('/moderation/domain-block-settings').then(setForm).catch(err => setError(err.message));
  }, [ops]);

  async function save(e) {
    e.preventDefault();
    setNotice('');
    try {
      setForm(await ops('/moderation/domain-block-settings', { method: 'PUT', body: form }));
      setError('');
      setNotice('Saved.');
    } catch (err) {
      setError(err.message);
    }
  }

  return (
    <Section title="Blocked servers on the about page" error={error}>
      {notice && <div className="auth-message">{notice}</div>}
      {!form ? <p className="admin-empty">Loading…</p> : (
        <form className="admin-form" onSubmit={save}>
          <div className="field">
            <label htmlFor="blocks-show">Show the list to</label>
            <select id="blocks-show" className="input" value={form.show} onChange={e => setForm(f => ({ ...f, show: e.target.value }))}>
              {VISIBILITIES.map(v => <option key={v.value} value={v.value}>{v.label}</option>)}
            </select>
          </div>
          <div className="field">
            <label htmlFor="blocks-rationale">Show public comments to</label>
            <select id="blocks-rationale" className="input" value={form.showRationale} onChange={e => setForm(f => ({ ...f, showRationale: e.target.value }))}>
              {VISIBILITIES.map(v => <option key={v.value} value={v.value}>{v.label}</option>)}
            </select>
          </div>
          <button className="btn btn--primary" type="submit">Save</button>
          <p className="field-hint admin-form__wide">
            Suspended and limited servers are listed at <a href="/about" target="_blank" rel="noopener">/about</a>; private notes never are.
          </p>
        </form>
      )}
    </Section>
  );
}

function DomainBlocksAdmin() {
  const ops = useOps();
  const [search, setSearch] = useState('');
  const [query, setQuery] = useState('');
  const list = useOpsList(`/moderation/blocked-domains${query ? `?q=${encodeURIComponent(query)}` : ''}`);
  const [form, setForm] = useState(EMPTY_BLOCK);
  const [notice, setNotice] = useState('');
  const [confirming, setConfirming] = useState(false);
  const severity = SEVERITIES.find(x => x.value === form.severity);

  const set = key => e => setForm(f => ({ ...f, [key]: e.target.type === 'checkbox' ? e.target.checked : e.target.value }));

  function submit(e) {
    e.preventDefault();
    if (form.severity === 'suspend') setConfirming(true);
    else add();
  }

  async function add() {
    setConfirming(false);
    setNotice('');
    try {
      const block = await ops('/moderation/blocked-domains', { method: 'POST', body: form });
      setForm(EMPTY_BLOCK);
      setNotice(block.severity === 'suspend'
        ? `Suspended ${block.domain}. What is kept from it is removed in the background.`
        : `Blocked ${block.domain}.`);
      list.reload();
    } catch (err) {
      list.setError(err.message);
    }
  }

  async function unblock(block) {
    try {
      await ops(`/moderation/blocked-domains/${block.id}`, { method: 'DELETE' });
      setNotice(block.severity === 'suspend' ? `Lifted the block of ${block.domain}. What its suspension removed stays removed.` : `Lifted the block of ${block.domain}.`);
      list.reload();
    } catch (err) {
      list.setError(err.message);
    }
  }

  const rows = list.rows ? list.rows.blocks : null;

  return (
    <Section title="Blocked domains" error={list.error}>
      {notice && <div className="auth-message">{notice}</div>}
      <p className="muted">
        A block covers the domain and its subdomains; the most specific block for a server applies.
      </p>
      <form className="admin-form" onSubmit={submit}>
        <div className="field">
          <label htmlFor="block-domain">Domain</label>
          <input id="block-domain" className="input" required placeholder="example.social" value={form.domain} onChange={set('domain')} />
        </div>
        <div className="field">
          <label htmlFor="block-severity">Severity</label>
          <select id="block-severity" className="input" value={form.severity} onChange={set('severity')}>
            {SEVERITIES.map(x => <option key={x.value} value={x.value}>{x.label}</option>)}
          </select>
        </div>
        <p className="field-hint admin-form__wide">{severity.hint}</p>
        <div className="field">
          <label htmlFor="block-reason">Private note</label>
          <input id="block-reason" className="input" maxLength={1000} value={form.reason} onChange={set('reason')} />
        </div>
        <div className="field">
          <label htmlFor="block-public">Public comment</label>
          <input id="block-public" className="input" maxLength={1000} value={form.publicComment} onChange={set('publicComment')} />
        </div>
        <label className="admin-check"><input type="checkbox" checked={form.rejectMedia} onChange={set('rejectMedia')} /> Reject media</label>
        <label className="admin-check"><input type="checkbox" checked={form.rejectReports} onChange={set('rejectReports')} /> Reject reports</label>
        <label className="admin-check"><input type="checkbox" checked={form.obfuscate} onChange={set('obfuscate')} /> Obfuscate in the public list</label>
        <button className="btn btn--primary" type="submit">Block domain</button>
      </form>

      {confirming && (
        <ConfirmDialog title={`Suspend ${form.domain.trim()}?`} confirmLabel="Suspend server" onConfirm={add} onCancel={() => setConfirming(false)}>
          <p>
            This covers its subdomains too. Everything from it is refused, follows both ways end, and its posts, comments and likes kept here are deleted.
            Lifting the block later doesn’t bring any of that back.
          </p>
        </ConfirmDialog>
      )}

      <DomainBlockImport ops={ops} onError={list.setError} onImported={message => { setNotice(message); list.reload(); }} />

      <form className="admin-toolbar admin-block-search" onSubmit={e => { e.preventDefault(); setQuery(search.trim()); }}>
        <span className="muted">{list.rows ? `${list.rows.total} blocked${query ? ` matching “${query}”` : ''}` : ''}</span>
        <div className="admin-actions">
          <label className="sr-only" htmlFor="block-search">Find a domain</label>
          <input id="block-search" className="input" type="search" placeholder="Find a domain" value={search} onChange={e => setSearch(e.target.value)} />
          <button className="btn btn--sm" type="submit">Find</button>
        </div>
      </form>
      <Table
        columns={['Domain', 'Severity', 'Also', 'Private note', 'Public comment', 'Added', '']}
        rows={rows}
        empty={query ? 'No blocked domains match.' : 'No blocked domains.'}
        renderRow={d => (
          <tr key={d.id}>
            <td>{d.domain}</td>
            <td>{SEVERITY_LABELS[d.severity] ?? d.severity}{d.severity === 'suspend' && !d.purged && <span className="muted"> (removing content)</span>}</td>
            <td>{[d.rejectMedia && 'Reject media', d.rejectReports && 'Reject reports', d.obfuscate && 'Obfuscated'].filter(Boolean).join(', ')}</td>
            <td className="admin-wrap">{d.reason}</td>
            <td className="admin-wrap">{d.publicComment}</td>
            <td>{formatDate(d.createdUtc)}</td>
            <td className="admin-actions">
              <button className="btn btn--sm" type="button" onClick={() => unblock(d)}>Unblock</button>
            </td>
          </tr>
        )}
      />
    </Section>
  );
}

function Moderation() {
  const ops = useOps();
  const { user: me } = useAuth();
  const users = useOpsList('/moderation/blocked-users');
  const reports = useOpsList('/moderation/reports?status=open');
  const [userForm, setUserForm] = useState({ remoteActorId: '', reason: '', shadowSilence: false });
  const [confirming, setConfirming] = useState(false);

  async function addUser() {
    setConfirming(false);
    try {
      await ops('/moderation/blocked-users', { method: 'POST', body: userForm });
      setUserForm({ remoteActorId: '', reason: '', shadowSilence: false });
      users.reload();
    } catch (err) {
      users.setError(err.message);
    }
  }

  async function unblock(path, list) {
    try {
      await ops(path, { method: 'DELETE' });
      list.reload();
    } catch (err) {
      list.setError(err.message);
    }
  }

  async function resolve(id) {
    try {
      await ops(`/moderation/reports/${id}/resolve`, { method: 'POST' });
      reports.reload();
    } catch (err) {
      reports.setError(err.message);
    }
  }

  return (
    <>
      <Section title="Open reports" error={reports.error}>
        <Table
          columns={['Reporter', 'Target', 'Reason', 'Reported', '']}
          rows={reports.rows}
          empty="No open reports."
          renderRow={r => (
            <tr key={r.id}>
              <td className="admin-wrap">{r.reporterUsername.startsWith('remote:') ? r.reporterUsername.slice('remote:'.length) : `@${r.reporterUsername}`}</td>
              <td className="admin-wrap"><ReportTarget report={r} /></td>
              <td>{r.reason}</td>
              <td>{formatDate(r.createdUtc)}</td>
              <td className="admin-actions">
                <button className="btn btn--sm" type="button" onClick={() => resolve(r.id)}>Resolve</button>
              </td>
            </tr>
          )}
        />
      </Section>

      {/* Domain blocks are federation policy, which only admins manage. */}
      {me?.isAdmin && <DomainBlockVisibility />}
      {me?.isAdmin && <DomainBlocksAdmin />}

      <Section title="Blocked and limited remote users" error={users.error}>
        <p className="muted">
          Blocking refuses everything from the account, ends its follows of people here and hides what is kept from it. Limiting keeps its posts out of public timelines, shows its
          comments only to its followers and the people they’re for, and makes its follows need approval; followers still see its posts. Lifting a block, or changing it to a limit, doesn’t bring back what was refused or its follows.
        </p>
        <form
          className="admin-form"
          onSubmit={e => {
            e.preventDefault();
            if (userForm.shadowSilence) addUser();
            else setConfirming(true);
          }}
        >
          <div className="field">
            <label htmlFor="block-actor">Actor ID</label>
            <input id="block-actor" className="input" required placeholder="https://example.social/users/name" value={userForm.remoteActorId} onChange={e => setUserForm(f => ({ ...f, remoteActorId: e.target.value }))} />
          </div>
          <div className="field">
            <label htmlFor="block-actor-reason">Reason</label>
            <input id="block-actor-reason" className="input" value={userForm.reason} onChange={e => setUserForm(f => ({ ...f, reason: e.target.value }))} />
          </div>
          <div className="field">
            <label htmlFor="block-actor-kind">Action</label>
            <select id="block-actor-kind" className="input" value={userForm.shadowSilence ? 'limit' : 'block'} onChange={e => setUserForm(f => ({ ...f, shadowSilence: e.target.value === 'limit' }))}>
              <option value="block">Block</option>
              <option value="limit">Limit</option>
            </select>
          </div>
          <button className="btn btn--primary" type="submit">{userForm.shadowSilence ? 'Limit user' : 'Block user'}</button>
        </form>
        {confirming && (
          <ConfirmDialog title="Block this account?" confirmLabel="Block user" onConfirm={addUser} onCancel={() => setConfirming(false)}>
            <p className="admin-wrap">{userForm.remoteActorId.trim()}</p>
            <p>
              Everything from it is refused, and its follows of people here end. Unblocking it later doesn’t bring those back: it would have to follow again.
            </p>
          </ConfirmDialog>
        )}
        <Table
          columns={['Actor', 'Action', 'Reason', 'Added', '']}
          rows={users.rows}
          empty="No blocked or limited users."
          renderRow={u => (
            <tr key={u.id}>
              <td className="admin-wrap">{u.remoteActorId}</td>
              <td>{u.shadowSilence ? 'Limited' : 'Blocked'}</td>
              <td>{u.reason}</td>
              <td>{formatDate(u.createdUtc)}</td>
              <td className="admin-actions">
                <button className="btn btn--sm" type="button" onClick={() => unblock(`/moderation/blocked-users/${u.id}`, users)}>{u.shadowSilence ? 'Lift' : 'Unblock'}</button>
              </td>
            </tr>
          )}
        />
      </Section>
    </>
  );
}

const DELIVERY_STATES = [
  ['queued', 'Queued'],
  ['retrying', 'Retrying'],
  ['deadletter', 'Dead letter'],
  ['delivered', 'Delivered'],
  ['cancelled', 'Cancelled'],
  ['all', 'All'],
];
const OUTBOUND_TYPES = ['Create', 'Update', 'Delete', 'Follow', 'Accept', 'Reject', 'Undo', 'Move', 'ProfileUpdateFanout'];
const INBOUND_TYPES = ['Follow', 'Undo', 'Like', 'Announce', 'Create', 'Update', 'Delete', 'Flag', 'Accept', 'Reject', 'Block', 'Move'];
const STATE_LABELS = { Queued: 'Queued', Retrying: 'Retrying', DeadLetter: 'Dead letter', Delivered: 'Delivered', Cancelled: 'Cancelled' };
const REFRESH_MS = 15_000;

// "https://mastodon.example/users/bob" as "mastodon.example/users/bob".
function shortActor(actor) {
  try {
    const url = new URL(actor);
    return `${url.host}${url.pathname}`;
  } catch {
    return actor || '';
  }
}

function prettyJson(raw) {
  try {
    return JSON.stringify(JSON.parse(raw), null, 2);
  } catch {
    return raw;
  }
}

// "Active" means heard from (an account fetched or a post arrived) in the last 30 days; see InstanceStatistics on the API.
function InstanceStats({ stats }) {
  const rows = [
    ['Total instances', stats.totalInstances],
    ['Active instances (30 days)', stats.activeInstances],
    ['Total posts', stats.totalPosts],
    ['Local posts', stats.localPosts],
    ['Total posts, past 24h', stats.totalPostsPastDay],
    ['Local posts, past 24h', stats.localPostsPastDay],
  ];
  return (
    <dl className="admin-kv">
      {rows.map(([label, value]) => (
        <div key={label}>
          <dt>{label}</dt>
          <dd>{value.toLocaleString()}</dd>
        </div>
      ))}
    </dl>
  );
}

function FederationStats({ summary }) {
  const rate = summary.successRate === null ? 'No attempts' : `${Math.round(summary.successRate * 100)}%`;
  return (
    <div className="admin-stats">
      <div className="admin-stat"><strong>{summary.queued}</strong><span>Queued</span></div>
      <div className="admin-stat"><strong>{summary.retrying}</strong><span>Failed, retrying</span></div>
      <div className="admin-stat"><strong>{summary.deadLetter}</strong><span>Dead letter</span></div>
      <div className="admin-stat"><strong>{summary.deliveredSince}</strong><span>Delivered, last {summary.windowHours}h</span></div>
      <div className="admin-stat"><strong>{summary.inboundSince}</strong><span>Received, last {summary.windowHours}h</span></div>
      <div className="admin-stat">
        <strong>{rate}</strong>
        <span>Delivery success, {summary.attemptsSince} attempts{summary.attemptsSince > 0 ? `, ${summary.averageResponseMs} ms avg` : ''}</span>
      </div>
    </div>
  );
}

function WorkerLine({ summary }) {
  const { worker, oldestWaitingUtc } = summary;
  return (
    <p className="muted admin-worker">
      {worker.lastRunUtc
        ? <>Delivery worker last ran <When value={worker.lastRunUtc} /> and sent {worker.lastRunDelivered}.</>
        : 'Delivery worker has not run since the API started.'}
      {oldestWaitingUtc && <> Oldest waiting delivery was queued <When value={oldestWaitingUtc} />.</>}
      {worker.lastError && (
        <span className="admin-worker__error"> Last worker error <When value={worker.lastErrorUtc} />: {worker.lastError}</span>
      )}
    </p>
  );
}

function StateBadge({ state, detail }) {
  return (
    <span className={`admin-state admin-state--${state.toLowerCase()}`} title={detail || undefined}>
      {STATE_LABELS[state] || state}
      {detail && <span className="admin-state__detail">{detail}</span>}
    </span>
  );
}

function TypeFilter({ id, types, value, onChange }) {
  return (
    <label className="admin-filter" htmlFor={id}>
      <span className="muted">Type</span>
      <select id={id} className="input input--sm" value={value} onChange={e => onChange(e.target.value)}>
        <option value="">All</option>
        {types.map(t => <option key={t} value={t}>{t}</option>)}
      </select>
    </label>
  );
}

function ActivityDetail({ id, refreshKey, onClose, onChanged }) {
  const ops = useOps();
  const [data, setData] = useState(null);
  const [error, setError] = useState('');

  useEffect(() => {
    let mounted = true;
    ops(`/federation/activities/${id}`)
      .then(result => { if (mounted) { setData(result); setError(''); } })
      .catch(err => { if (mounted) setError(err.message); });
    return () => { mounted = false; };
  }, [ops, id, refreshKey]);

  const activity = data?.activity;
  return (
    <Section
      title="Activity"
      error={error}
      actions={(
        <div className="admin-actions">
          {activity && <DeliveryActions activity={activity} refusal={data.requeueRefusal} onChanged={onChanged} onError={setError} />}
          <button className="btn btn--sm" type="button" onClick={onClose}>Close</button>
        </div>
      )}
    >
      {!data && !error && <p className="admin-empty">Loading…</p>}
      {data && (
        <div className="stack stack--md">
          {data.requeueRefusal && <p className="muted">{data.requeueRefusal}</p>}
          <dl className="admin-detail">
            <dt>Type</dt><dd>{activity.type} ({data.direction.toLowerCase()})</dd>
            <dt>Status</dt><dd><StateBadge state={activity.state} detail={activity.detail} /></dd>
            <dt>Local user</dt><dd>@{activity.username}</dd>
            {data.actor && <><dt>Actor</dt><dd className="admin-wrap">{data.actor}</dd></>}
            {activity.destinationInbox && <><dt>Destination</dt><dd className="admin-wrap">{activity.destinationInbox}</dd></>}
            <dt>Activity id</dt><dd className="admin-wrap">{activity.activityId}</dd>
            <dt>Created</dt><dd>{formatDate(activity.createdUtc)}</dd>
            {activity.deliveredUtc && <><dt>Delivered</dt><dd>{formatDate(activity.deliveredUtc)}</dd></>}
            {activity.nextRetryUtc && activity.state === 'Retrying' && <><dt>Next retry</dt><dd>{formatDate(activity.nextRetryUtc)}</dd></>}
          </dl>

          {data.direction === 'Outbound' && (
            <Table
              columns={['Attempt', 'When', 'Result', 'HTTP', 'Time', 'Error']}
              rows={data.attempts}
              empty="No delivery attempts yet."
              renderRow={a => (
                <tr key={a.attemptNumber + a.attemptedUtc}>
                  <td>{a.attemptNumber}</td>
                  <td><When value={a.attemptedUtc} /></td>
                  <td>{a.success ? 'Delivered' : 'Failed'}</td>
                  <td>{a.httpStatusCode ?? ''}</td>
                  <td>{a.responseTimeMs != null ? `${a.responseTimeMs} ms` : ''}</td>
                  <td className="admin-wrap">{a.errorMessage}</td>
                </tr>
              )}
            />
          )}

          <div>
            <span className="eyebrow">Payload</span>
            <pre className="admin-json">{prettyJson(data.payloadJson)}</pre>
          </div>
        </div>
      )}
    </Section>
  );
}

function DeliveryActions({ activity, refusal, onChanged, onError }) {
  const ops = useOps();
  // Not once what it's about has been changed, taken back or deleted.
  const canRetry = ['Retrying', 'DeadLetter', 'Cancelled'].includes(activity.state) && !activity.withdrawn && !refusal;
  const canCancel = ['Queued', 'Retrying', 'DeadLetter'].includes(activity.state);

  async function run(action) {
    try {
      await ops(`/federation/activities/${activity.id}/${action}`, { method: 'POST' });
      onChanged();
    } catch (err) {
      onError(err.message);
    }
  }

  return (
    <>
      {canRetry && (
        <button className="btn btn--sm" type="button" onClick={() => run('retry')}>
          {activity.state === 'Retrying' ? 'Retry now' : 'Requeue'}
        </button>
      )}
      {canCancel && <button className="btn btn--sm btn--danger" type="button" onClick={() => run('cancel')}>Cancel</button>}
    </>
  );
}

// An inactive relay only followed this server, before that stopped being enough to get its posts.
const RELAY_STATES = { active: 'Active', pending: 'Pending', inactive: 'Not used: subscribe to its inbox to use it' };

function Federation() {
  const ops = useOps();
  const [refreshKey, setRefreshKey] = useState(0);
  const [autoRefresh, setAutoRefresh] = useState(true);
  const [state, setState] = useState('queued');
  const [outboundType, setOutboundType] = useState('');
  const [inboundType, setInboundType] = useState('');
  const [selected, setSelected] = useState(null);

  const outboundQuery = `/federation/outbound?state=${state}&limit=100${outboundType ? `&type=${encodeURIComponent(outboundType)}` : ''}`;
  const inboundQuery = `/federation/inbound?limit=50${inboundType ? `&type=${encodeURIComponent(inboundType)}` : ''}`;
  const summary = useOpsList('/federation/summary', refreshKey);
  const outbound = useOpsList(outboundQuery, refreshKey);
  const inbound = useOpsList(inboundQuery, refreshKey);
  const servers = useOpsList('/federation/destinations?days=7', refreshKey);
  const relay = useOpsList('/federation/relay');
  const [relayInbox, setRelayInbox] = useState('');
  const [leavingRelayId, setLeavingRelayId] = useState(null);

  useEffect(() => {
    if (!autoRefresh) return undefined;
    const timer = setInterval(() => setRefreshKey(k => k + 1), REFRESH_MS);
    return () => clearInterval(timer);
  }, [autoRefresh]);

  const refresh = () => setRefreshKey(k => k + 1);

  async function setParticipation(enabled) {
    try {
      await ops('/federation/relay/participation', { method: 'POST', body: { enabled } });
      relay.reload();
    } catch (err) {
      relay.setError(err.message);
    }
  }

  // Mastodon-style relays pass on our posts only once we follow them.
  async function subscribeToRelay(e) {
    e.preventDefault();
    try {
      await ops('/federation/relay/subscriptions', { method: 'POST', body: { inbox: relayInbox.trim() } });
      setRelayInbox('');
      relay.reload();
    } catch (err) {
      relay.setError(err.message);
    }
  }

  async function leaveRelay(id) {
    try {
      await ops(`/federation/relay/subscriptions/${id}`, { method: 'DELETE' });
      relay.reload();
    } catch (err) {
      relay.setError(err.message);
    } finally {
      setLeavingRelayId(null);
    }
  }

  return (
    <>
      <Section
        title="Federation"
        error={summary.error}
        actions={(
          <div className="admin-actions">
            <label className="admin-check">
              <input type="checkbox" checked={autoRefresh} onChange={e => setAutoRefresh(e.target.checked)} />
              Refresh every 15s
            </label>
            <button className="btn btn--sm" type="button" onClick={refresh}>Refresh</button>
          </div>
        )}
      >
        {!summary.rows && !summary.error && <p className="admin-empty">Loading…</p>}
        {summary.rows && (
          <>
            <FederationStats summary={summary.rows} />
            <WorkerLine summary={summary.rows} />
          </>
        )}
      </Section>

      {selected && (
        <ActivityDetail
          id={selected}
          refreshKey={refreshKey}
          onClose={() => setSelected(null)}
          onChanged={refresh}
        />
      )}

      <Section
        title="Outgoing deliveries"
        error={outbound.error}
        actions={<TypeFilter id="outbound-type" types={OUTBOUND_TYPES} value={outboundType} onChange={setOutboundType} />}
      >
        <div className="row admin-filters" role="group" aria-label="Delivery state">
          {DELIVERY_STATES.map(([value, label]) => (
            <button
              key={value}
              type="button"
              className={`chip${state === value ? ' is-on' : ''}`}
              aria-pressed={state === value}
              onClick={() => setState(value)}
            >
              {label}
              {summary.rows && value === 'queued' && ` (${summary.rows.queued})`}
              {summary.rows && value === 'retrying' && ` (${summary.rows.retrying})`}
              {summary.rows && value === 'deadletter' && ` (${summary.rows.deadLetter})`}
            </button>
          ))}
        </div>
        <Table
          columns={['Queued', 'Type', 'From', 'To', 'Status', 'Attempts', 'Next retry', '']}
          rows={outbound.rows}
          empty="Nothing here."
          renderRow={a => (
            <tr key={a.id} className={selected === a.id ? 'is-selected' : undefined}>
              <td><When value={a.createdUtc} /></td>
              <td>{a.type}</td>
              <td>@{a.username}</td>
              <td className="admin-wrap" title={a.destinationInbox || undefined}>{a.destinationHost || 'All followers'}</td>
              <td><StateBadge state={a.state} detail={a.detail} /></td>
              <td>{a.attempts}</td>
              <td>{a.state === 'Retrying' && <When value={a.nextRetryUtc} />}</td>
              <td className="admin-actions">
                <button className="btn btn--sm" type="button" onClick={() => setSelected(a.id)}>View</button>
                <DeliveryActions activity={a} onChanged={refresh} onError={outbound.setError} />
              </td>
            </tr>
          )}
        />
      </Section>

      <Section
        title="Incoming activities"
        error={inbound.error}
        actions={<TypeFilter id="inbound-type" types={INBOUND_TYPES} value={inboundType} onChange={setInboundType} />}
      >
        <Table
          columns={['Received', 'Type', 'From', 'To', '']}
          rows={inbound.rows}
          empty="Nothing received yet."
          renderRow={a => (
            <tr key={a.id} className={selected === a.id ? 'is-selected' : undefined}>
              <td><When value={a.createdUtc} /></td>
              <td>{a.type}</td>
              <td className="admin-wrap" title={a.actor || undefined}>{shortActor(a.actor)}</td>
              <td>@{a.username}</td>
              <td className="admin-actions">
                <button className="btn btn--sm" type="button" onClick={() => setSelected(a.id)}>View</button>
              </td>
            </tr>
          )}
        />
      </Section>

      <Section title="Remote servers, last 7 days" error={servers.error}>
        <Table
          columns={['Server', 'Waiting', 'Attempts', 'Success', 'Last success', 'Last failure', 'Last error']}
          rows={servers.rows}
          empty="No deliveries in the last 7 days."
          renderRow={s => (
            <tr key={s.host}>
              <td className="admin-wrap">{s.host}</td>
              <td>{s.waiting}</td>
              <td>{s.attempts}</td>
              <td>{s.attempts ? `${Math.round((s.successes / s.attempts) * 100)}%` : ''}</td>
              <td><When value={s.lastSuccessUtc} /></td>
              <td><When value={s.lastFailureUtc} /></td>
              <td className="admin-wrap">{s.lastError}</td>
            </tr>
          )}
        />
      </Section>

      <Section
        title="Relays"
        error={relay.error}
        actions={relay.rows && (
          <button className="btn btn--sm" type="button" onClick={() => setParticipation(!relay.rows.enabled)}>
            {relay.rows.enabled ? 'Disable relay participation' : 'Enable relay participation'}
          </button>
        )}
      >
        <p className="muted">
          Participation is {relay.rows?.enabled ? 'on' : 'off'}. Public posts go to active relays while it&apos;s on. Relays
          you haven&apos;t subscribed to can&apos;t follow this server.
        </p>
        <form className="admin-form" onSubmit={subscribeToRelay}>
          <div className="field">
            <label htmlFor="relay-inbox">Relay inbox</label>
            <input id="relay-inbox" className="input" type="url" required placeholder="https://relay.example/inbox" value={relayInbox} onChange={e => setRelayInbox(e.target.value)} />
          </div>
          <button className="btn btn--primary" type="submit">Subscribe</button>
        </form>
        <Table
          columns={['Relay actor', 'Inbox', 'State', 'Since', '']}
          rows={relay.rows ? relay.rows.subscriptions : null}
          empty="No relay subscriptions."
          renderRow={r => (
            <tr key={r.id}>
              <td className="admin-wrap">{r.relayActorId || 'Waiting for the relay to accept'}</td>
              <td className="admin-wrap">{r.relayInbox}</td>
              <td>{RELAY_STATES[r.state] || r.state}</td>
              <td>{formatDate(r.createdUtc)}</td>
              <td>
                {leavingRelayId === r.id ? (
                  <span className="admin-actions">
                    <button className="btn btn--sm" type="button" onClick={() => leaveRelay(r.id)}>Confirm</button>
                    <button className="btn btn--sm" type="button" onClick={() => setLeavingRelayId(null)}>Cancel</button>
                  </span>
                ) : (
                  <button className="btn btn--sm" type="button" onClick={() => setLeavingRelayId(r.id)}>{r.followedByUs ? 'Unsubscribe' : 'Remove'}</button>
                )}
              </td>
            </tr>
          )}
        />
      </Section>
    </>
  );
}

// ---- Rules & policies ----

const RULE_TEXT_MAX = 300;
const RULE_HINT_MAX = 1000;

// One rule, viewed or edited in place.
function RuleRow({ rule, index, count, onSave, onDelete, onMove }) {
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState({ text: rule.text, hint: rule.hint || '' });
  const [confirming, setConfirming] = useState(false);

  if (editing) {
    return (
      <li className="admin-rule">
        <form
          className="stack stack--sm"
          onSubmit={async e => {
            e.preventDefault();
            if (await onSave(rule.id, draft)) setEditing(false);
          }}
        >
          <label className="sr-only" htmlFor={`rule-text-${rule.id}`}>Rule</label>
          <input id={`rule-text-${rule.id}`} className="input" required maxLength={RULE_TEXT_MAX} value={draft.text} onChange={e => setDraft(d => ({ ...d, text: e.target.value }))} />
          <label className="sr-only" htmlFor={`rule-hint-${rule.id}`}>Explanation</label>
          <textarea id={`rule-hint-${rule.id}`} className="input" rows={2} maxLength={RULE_HINT_MAX} placeholder="Explanation (optional)" value={draft.hint} onChange={e => setDraft(d => ({ ...d, hint: e.target.value }))} />
          <div className="admin-actions">
            <button className="btn btn--primary btn--sm" type="submit">Save</button>
            <button className="btn btn--sm" type="button" onClick={() => { setDraft({ text: rule.text, hint: rule.hint || '' }); setEditing(false); }}>Cancel</button>
          </div>
        </form>
      </li>
    );
  }

  return (
    <li className="admin-rule">
      <div className="admin-rule__body">
        <span className="admin-rule__number">{index + 1}</span>
        <span>
          <strong>{rule.text}</strong>
          {rule.hint && <span className="admin-rule__hint">{rule.hint}</span>}
        </span>
      </div>
      <div className="admin-actions">
        <button className="btn btn--sm" type="button" disabled={index === 0} onClick={() => onMove(index, -1)} aria-label={`Move rule ${index + 1} up`}>↑</button>
        <button className="btn btn--sm" type="button" disabled={index === count - 1} onClick={() => onMove(index, 1)} aria-label={`Move rule ${index + 1} down`}>↓</button>
        <button className="btn btn--sm" type="button" onClick={() => setEditing(true)}>Edit</button>
        {confirming ? (
          <>
            <button className="btn btn--danger btn--sm" type="button" onClick={() => onDelete(rule.id)}>Delete rule</button>
            <button className="btn btn--sm" type="button" onClick={() => setConfirming(false)}>Keep</button>
          </>
        ) : (
          <button className="btn btn--sm" type="button" onClick={() => setConfirming(true)}>Delete</button>
        )}
      </div>
    </li>
  );
}

function RulesEditor() {
  const ops = useOps();
  const { rows, error, setError, reload } = useOpsList('/rules');
  const [draft, setDraft] = useState({ text: '', hint: '' });

  async function run(action) {
    try {
      await action();
      setError('');
      await reload();
      return true;
    } catch (err) {
      setError(err.message);
      return false;
    }
  }

  const add = e => {
    e.preventDefault();
    run(async () => {
      await ops('/rules', { method: 'POST', body: draft });
      setDraft({ text: '', hint: '' });
    });
  };
  const save = (id, edit) => run(() => ops(`/rules/${id}`, { method: 'PUT', body: edit }));
  const remove = id => run(() => ops(`/rules/${id}`, { method: 'DELETE' }));
  const move = (index, step) => {
    const ids = rows.map(r => r.id);
    [ids[index], ids[index + step]] = [ids[index + step], ids[index]];
    return run(() => ops('/rules/order', { method: 'PUT', body: { ids } }));
  };

  return (
    <Section title="Server rules" error={error}>
      <p className="muted">
        Shown on <a href="/rules" target="_blank" rel="noopener">/rules</a> and on the sign-up form, where people agree to them.
        Keep each one short; the explanation is optional.
      </p>
      {rows === null && <p className="admin-empty">Loading…</p>}
      {rows?.length === 0 && <p className="admin-empty">No rules yet.</p>}
      {rows?.length > 0 && (
        <ol className="admin-rules">
          {rows.map((rule, i) => (
            <RuleRow key={rule.id} rule={rule} index={i} count={rows.length} onSave={save} onDelete={remove} onMove={move} />
          ))}
        </ol>
      )}
      <form className="admin-rule-form" onSubmit={add}>
        <div className="field">
          <label htmlFor="new-rule-text">New rule</label>
          <input id="new-rule-text" className="input" required maxLength={RULE_TEXT_MAX} placeholder="Only post photos you took" value={draft.text} onChange={e => setDraft(d => ({ ...d, text: e.target.value }))} />
        </div>
        <div className="field">
          <label htmlFor="new-rule-hint">Explanation (optional)</label>
          <textarea id="new-rule-hint" className="input" rows={2} maxLength={RULE_HINT_MAX} value={draft.hint} onChange={e => setDraft(d => ({ ...d, hint: e.target.value }))} />
        </div>
        <button className="btn btn--primary" type="submit">Add rule</button>
      </form>
    </Section>
  );
}

// The privacy policy or terms, in Markdown. The terms also take an effective date, a summary of changes and an
// optional email to every account, as on Mastodon.
function PolicyPageEditor({ slug, title }) {
  const ops = useOps();
  const [page, setPage] = useState(null);
  const [form, setForm] = useState(null);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const [saving, setSaving] = useState(false);
  const terms = slug === 'terms-of-service';

  useEffect(() => {
    fetchPolicyPage(slug)
      .then(found => {
        setPage(found);
        setForm({ markdown: found.markdown, effectiveDate: found.effectiveDate || '', changelog: found.changelog || '', notifyUsers: false });
      })
      .catch(err => setError(err.message));
  }, [slug]);

  async function save(e) {
    e.preventDefault();
    setSaving(true);
    setNotice('');
    try {
      const body = terms
        ? { markdown: form.markdown, effectiveDate: form.effectiveDate || null, changelog: form.changelog || null, notifyUsers: form.notifyUsers }
        : { markdown: form.markdown };
      const saved = await ops(`/pages/${slug}`, { method: 'PUT', body });
      setPage(saved);
      setForm(f => ({ ...f, notifyUsers: false }));
      setError('');
      setNotice(form.notifyUsers ? 'Saved. Every account with an email address is being told about the change.' : 'Saved.');
    } catch (err) {
      setError(err.message);
    } finally {
      setSaving(false);
    }
  }

  const set = key => e => setForm(f => ({ ...f, [key]: e.target.type === 'checkbox' ? e.target.checked : e.target.value }));

  return (
    <Section title={title} error={error}>
      {notice && <div className="auth-message">{notice}</div>}
      {!form ? <p className="admin-empty">Loading…</p> : (
        <form className="stack stack--sm" onSubmit={save}>
          <p className="muted">
            {page.updatedUtc
              ? <>Last saved {formatDate(page.updatedUtc)}{page.notifiedUtc && <> · accounts last emailed {formatDate(page.notifiedUtc)}</>}. </>
              : slug === 'privacy-policy' ? 'This is Studiofed’s standard policy, shown until you save your own. ' : 'Not published yet. '}
            Written in Markdown; HTML isn’t allowed. Shown at <a href={`/${slug}`} target="_blank" rel="noopener">/{slug}</a>.
          </p>
          <label className="sr-only" htmlFor={`page-${slug}`}>{title}</label>
          <textarea id={`page-${slug}`} className="input admin-page-editor" rows={18} value={form.markdown} onChange={set('markdown')} />
          {terms && (
            <div className="admin-form">
              <div className="field">
                <label htmlFor="terms-effective">Takes effect</label>
                <input id="terms-effective" className="input" type="date" value={form.effectiveDate} onChange={set('effectiveDate')} />
              </div>
              <div className="field admin-form__wide">
                <label htmlFor="terms-changelog">What’s changed (optional)</label>
                <textarea id="terms-changelog" className="input" rows={2} maxLength={5000} value={form.changelog} onChange={set('changelog')} />
              </div>
              <label className="admin-check">
                <input type="checkbox" checked={form.notifyUsers} onChange={set('notifyUsers')} /> Email every account about this change
              </label>
            </div>
          )}
          <div>
            <button className="btn btn--primary" type="submit" disabled={saving}>{saving ? 'Saving…' : `Save ${title.toLowerCase()}`}</button>
          </div>
        </form>
      )}
    </Section>
  );
}

function PoliciesAdmin() {
  return (
    <>
      <RulesEditor />
      {POLICY_PAGES.map(p => <PolicyPageEditor key={p.slug} slug={p.slug} title={p.title} />)}
    </>
  );
}

// ---- Announcements ----

const ANNOUNCEMENT_MAX = 5000;
const AUDIENCES = [
  { value: 'public', label: 'Everyone, signed out too' },
  { value: 'users', label: 'Signed-in users only' },
];
const EMPTY_ANNOUNCEMENT = { markdown: '', audience: 'public', startsUtc: '', endsUtc: '' };

// A datetime-local input's value (this browser's time) from an ISO time, and back.
function toLocalInput(value) {
  if (!value) return '';
  const d = new Date(value);
  return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
}
const fromLocalInput = value => (value ? new Date(value).toISOString() : null);

function AnnouncementForm({ id, initial, submitLabel, onSubmit, onCancel }) {
  const [form, setForm] = useState(initial);
  const set = key => e => setForm(f => ({ ...f, [key]: e.target.value }));

  return (
    <form
      className="admin-rule-form"
      onSubmit={async e => {
        e.preventDefault();
        const ok = await onSubmit({ ...form, startsUtc: fromLocalInput(form.startsUtc), endsUtc: fromLocalInput(form.endsUtc) });
        if (ok && !onCancel) setForm(EMPTY_ANNOUNCEMENT);
      }}
    >
      <div className="field">
        <label htmlFor={`${id}-text`}>Text (Markdown)</label>
        <textarea id={`${id}-text`} className="input" rows={3} required maxLength={ANNOUNCEMENT_MAX} value={form.markdown} onChange={set('markdown')} />
      </div>
      <div className="field">
        <label htmlFor={`${id}-audience`}>Shown to</label>
        <select id={`${id}-audience`} className="input" value={form.audience} onChange={set('audience')}>
          {AUDIENCES.map(a => <option key={a.value} value={a.value}>{a.label}</option>)}
        </select>
      </div>
      <div className="field">
        <label htmlFor={`${id}-starts`}>Starts (optional)</label>
        <input id={`${id}-starts`} className="input" type="datetime-local" value={form.startsUtc} onChange={set('startsUtc')} />
      </div>
      <div className="field">
        <label htmlFor={`${id}-ends`}>Ends (optional)</label>
        <input id={`${id}-ends`} className="input" type="datetime-local" value={form.endsUtc} onChange={set('endsUtc')} />
      </div>
      <div className="admin-actions">
        <button className="btn btn--primary btn--sm" type="submit">{submitLabel}</button>
        {onCancel && <button className="btn btn--sm" type="button" onClick={onCancel}>Cancel</button>}
      </div>
    </form>
  );
}

function AnnouncementRow({ announcement, onSave, onDelete }) {
  const [editing, setEditing] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const audience = AUDIENCES.find(a => a.value === announcement.audience)?.label;

  if (editing) {
    return (
      <li className="admin-rule">
        <AnnouncementForm
          id={`announcement-${announcement.id}`}
          initial={{
            markdown: announcement.markdown,
            audience: announcement.audience,
            startsUtc: toLocalInput(announcement.startsUtc),
            endsUtc: toLocalInput(announcement.endsUtc),
          }}
          submitLabel="Save"
          onSubmit={async edit => { const ok = await onSave(announcement.id, edit); if (ok) setEditing(false); return ok; }}
          onCancel={() => setEditing(false)}
        />
      </li>
    );
  }

  return (
    <li className="admin-rule">
      <div className="admin-rule__body">
        <span>
          <span className="announcement__body" dangerouslySetInnerHTML={{ __html: announcement.html }} />
          <span className="admin-rule__hint">
            {audience}
            {announcement.startsUtc && ` · from ${formatDate(announcement.startsUtc)}`}
            {announcement.endsUtc && ` · until ${formatDate(announcement.endsUtc)}`}
          </span>
        </span>
      </div>
      <div className="admin-actions">
        <button className="btn btn--sm" type="button" onClick={() => setEditing(true)}>Edit</button>
        {confirming ? (
          <>
            <button className="btn btn--danger btn--sm" type="button" onClick={() => onDelete(announcement.id)}>Delete announcement</button>
            <button className="btn btn--sm" type="button" onClick={() => setConfirming(false)}>Keep</button>
          </>
        ) : (
          <button className="btn btn--sm" type="button" onClick={() => setConfirming(true)}>Delete</button>
        )}
      </div>
    </li>
  );
}

function AnnouncementsAdmin() {
  const ops = useOps();
  const { rows, error, setError, reload } = useOpsList('/announcements');

  async function run(action) {
    try {
      await action();
      setError('');
      await reload();
      return true;
    } catch (err) {
      setError(err.message);
      return false;
    }
  }

  return (
    <Section title="Announcements" error={error}>
      <p className="muted">
        Shown as a banner at the top of every page while within their dates, until each person marks them read.
        Signed-in users who already marked one read don't see it again after an edit.
      </p>
      {rows === null && <p className="admin-empty">Loading…</p>}
      {rows?.length === 0 && <p className="admin-empty">No announcements yet.</p>}
      {rows?.length > 0 && (
        <ul className="admin-rules">
          {rows.map(a => (
            <AnnouncementRow
              key={a.id}
              announcement={a}
              onSave={(id, edit) => run(() => ops(`/announcements/${id}`, { method: 'PUT', body: edit }))}
              onDelete={id => run(() => ops(`/announcements/${id}`, { method: 'DELETE' }))}
            />
          ))}
        </ul>
      )}
      <AnnouncementForm
        id="new-announcement"
        initial={EMPTY_ANNOUNCEMENT}
        submitLabel="Publish announcement"
        onSubmit={edit => run(() => ops('/announcements', { method: 'POST', body: edit }))}
      />
    </Section>
  );
}

// The server's name, logo and home page. Saved changes show at once in this browser; elsewhere on the next load.
function BrandingAdmin() {
  // The form starts from the saved branding, so wait for it.
  return useBranding().loaded ? <BrandingForms /> : <p className="admin-empty">Loading…</p>;
}

function BrandingForms() {
  const { token } = useAuth();
  const branding = useBranding();
  const { setBranding } = branding;
  const [form, setForm] = useState(() => ({
    name: branding.name,
    landing: branding.landing,
    introHeadline: branding.introHeadline || '',
    introText: branding.introText || '',
    contactUsername: branding.contactUsername || '',
    contactEmail: branding.contactEmail || '',
  }));
  const [logo, setLogo] = useState(null);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const [busy, setBusy] = useState(false);

  async function run(action, done) {
    setBusy(true);
    setNotice('');
    try {
      setBranding(await action());
      setError('');
      setNotice(done);
      return true;
    } catch (err) {
      setError(err.message);
      return false;
    } finally {
      setBusy(false);
    }
  }

  function save(e) {
    e.preventDefault();
    run(() => saveBranding(token, form), 'Saved.');
  }

  function upload(e) {
    e.preventDefault();
    const form = e.currentTarget;
    run(() => uploadLogo(token, logo), 'Logo uploaded.').then(ok => { if (ok) { setLogo(null); form.reset(); } });
  }

  const set = key => e => setForm(f => ({ ...f, [key]: e.target.value }));

  return (
    <>
      <Section title="Name, home page and contact" error={error}>
        {notice && <div className="auth-message">{notice}</div>}
        <form className="stack stack--sm" onSubmit={save}>
          <div className="field">
            <label htmlFor="branding-name">Server name</label>
            <input id="branding-name" className="input" maxLength={50} placeholder="Studiofed" value={form.name} onChange={set('name')} />
            <span className="field-hint">Shown in the sidebar, page titles, link previews and emails. Leave it blank for Studiofed.</span>
          </div>
          <fieldset className="admin-fieldset">
            <legend>Home page</legend>
            {LANDINGS.map(l => (
              <label key={l.value} className="admin-check">
                <input type="radio" name="branding-landing" value={l.value} checked={form.landing === l.value} onChange={set('landing')} />
                {l.label}
              </label>
            ))}
          </fieldset>
          {form.landing === 'custom' && (
            <>
              <div className="field">
                <label htmlFor="branding-headline">Headline</label>
                <input id="branding-headline" className="input" maxLength={200} value={form.introHeadline} onChange={set('introHeadline')} />
              </div>
              <div className="field">
                <label htmlFor="branding-text">Text</label>
                <textarea id="branding-text" className="input" rows={4} maxLength={2000} value={form.introText} onChange={set('introText')} />
                <span className="field-hint">Plain text; line breaks are kept.</span>
              </div>
            </>
          )}
          <fieldset className="admin-fieldset">
            <legend>Contact</legend>
            <div className="field">
              <label htmlFor="branding-contact-username">Contact username</label>
              <input id="branding-contact-username" className="input" placeholder="username" autoComplete="off" value={form.contactUsername} onChange={set('contactUsername')} />
              <span className="field-hint">An account on this server, shown on the about page as the server&apos;s admin.</span>
            </div>
            <div className="field">
              <label htmlFor="branding-contact-email">Contact email</label>
              <input id="branding-contact-email" className="input" type="email" maxLength={254} autoComplete="off" value={form.contactEmail} onChange={set('contactEmail')} />
              <span className="field-hint">Shown publicly on the about page.</span>
            </div>
          </fieldset>
          <div>
            <button className="btn btn--primary" type="submit" disabled={busy}>{busy ? 'Saving…' : 'Save branding'}</button>
          </div>
        </form>
      </Section>

      <Section title="Logo">
        <form className="stack stack--sm" onSubmit={upload}>
          <p className="muted">
            {branding.logoUrl
              ? <>Current logo: <img className="brand-logo admin-logo-preview" src={resolveMediaUrl(branding.logoUrl)} alt="The current logo" /></>
              : 'Using the built-in aperture mark.'}
          </p>
          <div className="field">
            <label htmlFor="branding-logo">Image file</label>
            <input id="branding-logo" className="input" type="file" accept="image/*" onChange={e => setLogo(e.target.files?.[0] || null)} />
            <span className="field-hint">Shown 28 pixels high and at most 56 wide, beside the name. Stored as a WebP up to 512 pixels wide; SVGs can&apos;t be used.</span>
          </div>
          <div className="admin-actions">
            <button className="btn btn--primary" type="submit" disabled={busy || !logo}>Upload logo</button>
            {branding.logoUrl && (
              <button className="btn" type="button" disabled={busy} onClick={() => run(() => removeLogo(token), 'Logo removed.')}>Use the built-in mark</button>
            )}
          </div>
        </form>
      </Section>
    </>
  );
}

function EmojiAdmin() {
  const [refreshKey, setRefreshKey] = useState(0);
  const changed = () => setRefreshKey(k => k + 1);
  return (
    <>
      <EmojiUpload onAdded={changed} />
      <EmojiList title="This server’s emoji" refreshKey={refreshKey} onChanged={changed} />
      <EmojiList title="Emoji from other servers" remote refreshKey={refreshKey} onChanged={changed} />
    </>
  );
}

function EmojiUpload({ onAdded }) {
  const ops = useOps();
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  async function upload(e) {
    e.preventDefault();
    const form = e.currentTarget;
    setBusy(true);
    try {
      await ops('/emojis', { method: 'POST', body: new FormData(form) });
      setError('');
      form.reset();
      onAdded();
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  return (
    <Section title="Add an emoji" error={error}>
      <form className="admin-form" onSubmit={upload}>
        <div className="field">
          <label htmlFor="emoji-shortcode">Shortcode</label>
          <input id="emoji-shortcode" name="shortcode" className="input" required minLength={2} maxLength={128} pattern="[a-zA-Z0-9_]+" placeholder="fox_wave" autoComplete="off" />
          <span className="field-hint">Letters, digits and underscores. People type it between colons.</span>
        </div>
        <div className="field">
          <label htmlFor="emoji-category">Category</label>
          <input id="emoji-category" name="category" className="input" maxLength={100} autoComplete="off" />
          <span className="field-hint">The picker heading it goes under. Optional.</span>
        </div>
        <div className="field">
          <label htmlFor="emoji-file">Image</label>
          <input id="emoji-file" name="file" className="input" type="file" required accept="image/png,image/gif,image/webp" />
          <span className="field-hint">A PNG, GIF or WebP smaller than 256 KB.</span>
        </div>
        <button className="btn btn--primary" type="submit" disabled={busy}>{busy ? 'Uploading…' : 'Add emoji'}</button>
      </form>
    </Section>
  );
}

// This server's emoji or, with remote, the ones seen from others, which can be copied here or disabled.
function EmojiList({ title, remote = false, refreshKey, onChanged }) {
  const ops = useOps();
  const [search, setSearch] = useState({ shortcode: '', domain: '' });
  const [filter, setFilter] = useState(search);
  const [page, setPage] = useState(1);
  const [confirmingId, setConfirmingId] = useState(null);
  const list = useOpsList(`/emojis?${new URLSearchParams({ remote, page, ...filter })}`, refreshKey);

  async function run(path, init) {
    try {
      await ops(`/emojis/${path}`, init);
      setConfirmingId(null);
      onChanged();
    } catch (err) {
      list.setError(err.message);
    }
  }

  const patch = (emoji, body) => run(emoji.id, { method: 'PATCH', body });
  const set = key => e => setSearch(s => ({ ...s, [key]: e.target.value }));

  return (
    <Section title={title} error={list.error}>
      <form className="admin-toolbar" onSubmit={e => { e.preventDefault(); setPage(1); setFilter(search); }}>
        <div className="admin-actions">
          <input className="input" type="search" aria-label={`Find a shortcode in ${title}`} placeholder="Shortcode" value={search.shortcode} onChange={set('shortcode')} />
          {remote && <input className="input" type="search" aria-label="Find a server’s emoji" placeholder="Server" value={search.domain} onChange={set('domain')} />}
          <button className="btn btn--sm" type="submit">Find</button>
        </div>
      </form>
      <Table
        columns={['', 'Shortcode', remote ? 'Server' : 'Category', '', '']}
        rows={list.rows?.items ?? null}
        empty={filter.shortcode || filter.domain ? 'No emoji match.' : remote ? 'None seen yet. They appear here as posts and profiles use them.' : 'No custom emoji yet.'}
        renderRow={x => (
          <tr key={x.id} className={`admin-emoji-row${x.disabled ? ' admin-row--muted' : ''}`}>
            <td>{x.url ? <img className="admin-emoji" src={resolveMediaUrl(x.url)} alt="" loading="lazy" /> : <span className="muted">Waiting</span>}</td>
            <td>:{x.shortcode}:</td>
            <td>
              {remote ? x.domain : (
                <input
                  key={x.category}
                  className="input"
                  aria-label={`Category of :${x.shortcode}:`}
                  maxLength={100}
                  defaultValue={x.category || ''}
                  onBlur={e => { if (e.target.value.trim() !== (x.category || '')) patch(x, { category: e.target.value }); }}
                />
              )}
            </td>
            <td>{[x.disabled && 'Disabled', !remote && !x.visibleInPicker && 'Not in the picker', remote && x.hasLocal && 'Also here'].filter(Boolean).join(', ')}</td>
            <td>
              <div className="admin-actions">
                {remote
                  ? <button className="btn btn--sm" type="button" disabled={!x.url} onClick={() => run(`${x.id}/copy`, { method: 'POST' })}>{x.hasLocal ? 'Copy over ours' : 'Copy'}</button>
                  : <button className="btn btn--sm" type="button" onClick={() => patch(x, { visibleInPicker: !x.visibleInPicker })}>{x.visibleInPicker ? 'Unlist' : 'List'}</button>}
                <button className="btn btn--sm" type="button" onClick={() => patch(x, { disabled: !x.disabled })}>{x.disabled ? 'Enable' : 'Disable'}</button>
                {confirmingId === x.id ? (
                  <>
                    <button className="btn btn--sm btn--danger" type="button" onClick={() => run(x.id, { method: 'DELETE' })}>Delete</button>
                    <button className="btn btn--sm" type="button" onClick={() => setConfirmingId(null)}>Keep</button>
                  </>
                ) : (
                  <button className="btn btn--sm" type="button" onClick={() => setConfirmingId(x.id)}>Delete</button>
                )}
              </div>
            </td>
          </tr>
        )}
      />
      {(page > 1 || list.rows?.hasMore) && (
        <div className="admin-actions">
          <button className="btn btn--sm" type="button" disabled={page === 1} onClick={() => setPage(p => p - 1)}>Previous</button>
          <button className="btn btn--sm" type="button" disabled={!list.rows?.hasMore} onClick={() => setPage(p => p + 1)}>Next</button>
        </div>
      )}
    </Section>
  );
}

export function AdminPage() {
  const { user, sessionPending } = useAuth();
  const tabs = user?.isAdmin ? TABS : MODERATOR_TABS;
  // ?tab=sign-ups (the link in review emails) opens that tab.
  const [tab, setTab] = useState(() => {
    const wanted = new URLSearchParams(window.location.search).get('tab');
    return tabs.find(t => t.toLowerCase().replace(/\s+/g, '-') === wanted) ?? tabs[0];
  });

  if (!user?.isStaff) {
    return (
      <main className="container container--wide stack stack--md">
        <div className="topbar">
          <h1 className="topbar__title">Administration</h1>
        </div>
        {sessionPending
          ? <AccountLoading />
          : <div className="auth-error">You need to be a moderator or admin to see this.</div>}
      </main>
    );
  }

  return (
    <main className="container container--wide stack stack--lg">
      <header className="topbar">
        <h1 className="topbar__title">Administration</h1>
      </header>

      <div className="admin-tabs" role="tablist" aria-label="Administration sections">
        {tabs.map(t => (
          <button
            key={t}
            className={`chip${tab === t ? ' is-on' : ''}`}
            type="button"
            role="tab"
            aria-selected={tab === t}
            onClick={() => setTab(t)}
          >
            {t}
          </button>
        ))}
      </div>

      {tab === 'Overview' && <Overview />}
      {tab === 'Users' && <Users />}
      {tab === 'Sign-ups' && <SignUps />}
      {tab === 'Follow requests' && user.isAdmin && <FollowRequests />}
      {tab === 'Moderation' && <Moderation />}
      {tab === 'Federation' && user.isAdmin && <Federation />}
      {tab === 'Rules & policies' && user.isAdmin && <PoliciesAdmin />}
      {tab === 'Announcements' && user.isAdmin && <AnnouncementsAdmin />}
      {tab === 'Branding' && user.isAdmin && <BrandingAdmin />}
      {tab === 'Emoji' && user.isAdmin && <EmojiAdmin />}
    </main>
  );
}
