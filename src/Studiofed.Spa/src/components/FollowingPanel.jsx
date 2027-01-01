import { useEffect, useState } from 'react';
import { AccountCard } from './AccountCard';
import { listFollowing, lookupAccount } from '../api/follows';
import { FormMessage } from './FormMessage';

// The Following tab: find someone by handle (here or on another server) and follow them, and the list of
// accounts you follow or have asked to. `onChange` fires after any follow or unfollow.
export function FollowingPanel({ token, onChange }) {
  const [accounts, setAccounts] = useState([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [query, setQuery] = useState('');
  const [found, setFound] = useState(null);
  const [searching, setSearching] = useState(false);
  const [searchError, setSearchError] = useState('');

  useEffect(() => {
    let mounted = true;
    listFollowing(token)
      .then(rows => { if (mounted) setAccounts(rows); })
      .catch(err => { if (mounted) setError(err.message); })
      .finally(() => { if (mounted) setLoading(false); });
    return () => { mounted = false; };
  }, [token]);

  async function search(event) {
    event.preventDefault();
    const q = query.trim();
    if (!q) return;
    setSearching(true);
    setSearchError('');
    setFound(null);
    try {
      setFound(await lookupAccount(token, q));
    } catch (err) {
      setSearchError(err.message);
    } finally {
      setSearching(false);
    }
  }

  function changed(account) {
    setAccounts(rows => {
      const rest = rows.filter(row => row.handle !== account.handle);
      return account.state === 'none' ? rest : [account, ...rest];
    });
    setFound(current => (current?.handle === account.handle ? account : current));
    onChange?.();
  }

  return (
    <div className="stack stack--md following-panel">
      <form className="following-search" onSubmit={search} role="search">
        <label htmlFor="following-search">Find someone to follow</label>
        <div className="remote-follow__row">
          <input
            id="following-search"
            aria-invalid={Boolean(searchError)}
            aria-describedby="following-search-error"
            className="input"
            placeholder="@name@mastodon.social or a profile link"
            autoComplete="off"
            spellCheck="false"
            value={query}
            onChange={event => { setQuery(event.target.value); setSearchError(''); }}
          />
          <button className="btn" type="submit" disabled={searching || !query.trim()}>{searching ? 'Looking…' : 'Look up'}</button>
        </div>
        <p className="field-hint">People here by name, like @alice. People elsewhere by their full handle.</p>
      </form>

      <FormMessage id="following-search-error" error={searchError} />
      {found && (
        found.state === null
          ? <div className="profile-panel-empty">That’s you.</div>
          : <AccountCard account={found} token={token} onChange={changed} />
      )}

      <h2 className="eyebrow">You follow</h2>
      <FormMessage error={error} />
      {loading && <div className="profile-panel-empty">Loading…</div>}
      {!loading && !error && accounts.length === 0 && <div className="profile-panel-empty">You don’t follow anyone yet.</div>}
      {accounts.map(account => (
        <AccountCard key={account.handle} account={account} token={token} onChange={changed} compact />
      ))}
    </div>
  );
}
