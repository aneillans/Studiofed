import { useEffect, useMemo, useState } from 'react';
import { Link, Navigate, useNavigate, useParams } from 'react-router-dom';
import { useAuth, getAuthBase } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { GalleryWall } from '../components/GalleryWall';
import { LoadMore } from '../components/LoadMore';
import { usePagedPosts } from '../hooks/usePagedPosts';
import { useReloadOnRecovery } from '../hooks/useReloadOnRecovery';
import { ProfileHeader } from '../components/ProfileHeader';
import { FollowButton } from '../components/FollowButton';
import { AccountCard } from '../components/AccountCard';
import { EmojiText } from '../components/EmojiText';
import { lookupAccount } from '../api/follows';
import { ProfileAlbums } from '../components/ProfileAlbums';
import '../styles/profile-page.css';

const HOME_SERVER_KEY = 'studiofed_home_server';

// "mastodon.social", "https://mastodon.social/", "@me@mastodon.social" → "mastodon.social"; anything else → null.
function serverHost(value) {
  const trimmed = value.trim().replace(/^@?[^@\s/]+@/, '');
  if (!trimmed) return null;
  try {
    const url = new URL(trimmed.includes('://') ? trimmed : `https://${trimmed}`);
    return /^[a-z0-9-]+(\.[a-z0-9-]+)+(:\d+)?$/i.test(url.host) ? url.host : null;
  } catch {
    return null;
  }
}

// Following from another server: Mastodon and compatible servers open their own follow page for a
// remote account at /authorize_interaction?uri=…; anywhere else, people search for the handle.
function RemoteFollowPanel({ profile }) {
  const [server, setServer] = useState(() => localStorage.getItem(HOME_SERVER_KEY) || '');
  const [error, setError] = useState('');

  function submit(event) {
    event.preventDefault();
    const host = serverHost(server);
    if (!host) {
      setError('Enter your server’s address, like mastodon.social.');
      return;
    }
    localStorage.setItem(HOME_SERVER_KEY, host);
    window.location.assign(`https://${host}/authorize_interaction?uri=${encodeURIComponent(profile.actorUrl)}`);
  }

  return (
    <form className="remote-follow stack stack--sm" onSubmit={submit}>
      <p>
        Follow {profile.handle} from your account on Mastodon or another fediverse server.
        {profile.manuallyApprovesFollowers && ` ${profile.displayName} approves followers, so your request waits until they accept it.`}
      </p>
      <label htmlFor="remote-follow-server">Your server</label>
      <div className="remote-follow__row">
        <input
          id="remote-follow-server"
          className="input"
          placeholder="mastodon.social"
          autoComplete="off"
          spellCheck="false"
          value={server}
          onChange={event => { setServer(event.target.value); setError(''); }}
        />
        <button className="btn btn--primary" type="submit">Continue</button>
      </div>
      {error && <div className="auth-error">{error}</div>}
      <p className="field-hint">Or search for {profile.handle} in your app.</p>
    </form>
  );
}

// /@user@server: signed-in people can look the account up and follow it from here. Anyone sees the posts kept here
// from it, unless the server only shows those to people signed in.
function RemoteAccount({ username, remoteHost, token }) {
  const handle = `@${username}@${remoteHost}`;
  const host = serverHost(remoteHost);
  const [result, setResult] = useState({ status: token ? 'loading' : 'signed-out', account: null, error: '' });
  const following = result.account?.state === 'following';
  const recovered = useReloadOnRecovery(result.status === 'error');

  // Posts kept here: since someone on this server followed them, or that someone they follow boosted. Reloaded when
  // the viewer's follow changes, since followers see followers-only posts too.
  const paged = usePagedPosts(`${getAuthBase()}/remote-posts?handle=${encodeURIComponent(`${username}@${remoteHost}`)}`, { token, pageSize: 24, reloadKey: following });
  const shownPosts = paged.loading ? [] : paged.items;

  useEffect(() => {
    if (!token) return undefined;
    let mounted = true;
    setResult({ status: 'loading', account: null, error: '' });
    lookupAccount(token, handle)
      .then(account => { if (mounted) setResult({ status: 'ready', account, error: '' }); })
      .catch(error => { if (mounted) setResult({ status: 'error', account: null, error: error.message }); });
    return () => { mounted = false; };
  }, [token, handle, recovered]);

  // A handle on this server (people sometimes type the full form) belongs on its own page.
  if (result.account?.kind === 'local') {
    return <Navigate to={result.account.profileUrl} replace />;
  }

  const gallery = shownPosts.length > 0 && (
    <section className="remote-gallery" aria-label={`Posts from ${handle}`}>
      <GalleryWall posts={shownPosts} token={token} />
      <LoadMore paged={paged} />
    </section>
  );

  return (
    <Message title={handle} after={gallery}>
      {result.status === 'loading' && <p className="profile-login-empty__text">Looking up {handle}…</p>}
      {result.status === 'ready' && (
        <div className="remote-account stack stack--md">
          {result.account.headerUrl && (
            <div className="profile-banner">
              <img className="profile-banner__image" src={result.account.headerUrl} alt="" referrerPolicy="no-referrer" decoding="async" />
            </div>
          )}
          <AccountCard account={result.account} token={token} onChange={account => setResult(current => ({ ...current, account }))} />
          {shownPosts.length > 0 ? (
            <p className="field-hint">Photo posts kept here, below. Everything else is on {host || remoteHost}.</p>
          ) : (
            <p className="field-hint">
              {following
                ? 'No photo posts from them yet. New ones show here and in your feed.'
                : 'Their photo posts show in your feed once you follow them.'}
            </p>
          )}
        </div>
      )}
      {result.status === 'error' && <p className="profile-login-empty__text">{result.error}</p>}
      {result.status === 'signed-out' && (
        <>
          <p className="profile-login-empty__text">
            This account is on another server. Sign in to follow it from here.
            {shownPosts.length > 0 && ' Photo posts kept here are below.'}
          </p>
          <Link className="btn btn--primary" to="/auth">Sign in</Link>
        </>
      )}
      {host && <a className="btn" href={`https://${host}/@${encodeURIComponent(username)}`} rel="noreferrer noopener">View on {host}</a>}
    </Message>
  );
}

function Message({ title, children, after }) {
  return (
    <main>
      <div className="topbar"><span className="topbar__title">{title}</span></div>
      <div className="profile-login-empty">{children}</div>
      {after}
    </main>
  );
}

// A person's public page, at /@username (Mastodon style) or /username (Pixelfed style, which redirects here).
export function PublicProfilePage() {
  const { handle = '' } = useParams();
  const navigate = useNavigate();
  const { token } = useAuth();
  const { name: siteName } = useBranding();
  const authBase = useMemo(() => getAuthBase(), []);
  const [username, remoteHost] = handle.replace(/^@/, '').split('@');
  const [result, setResult] = useState({ status: 'loading', profile: null, error: '' });
  const [followOpen, setFollowOpen] = useState(false);
  const [tab, setTab] = useState('Posts');
  const recovered = useReloadOnRecovery(result.status === 'error');

  useEffect(() => {
    if (remoteHost) return undefined;
    let mounted = true;
    const headers = token ? { Authorization: `Bearer ${token}` } : {};
    setResult({ status: 'loading', profile: null, error: '' });
    setFollowOpen(false);

    fetch(`${authBase}/users/${encodeURIComponent(username)}`, { headers })
      .then(response => {
        if (response.status === 404) return null;
        if (!response.ok) throw new Error(`Could not load this profile (${response.status}).`);
        return response.json();
      })
      .then(profile => {
        if (mounted) setResult(profile ? { status: 'ready', profile, error: '' } : { status: 'missing', profile: null, error: '' });
      })
      .catch(error => { if (mounted) setResult({ status: 'error', profile: null, error: error.message }); });

    return () => { mounted = false; };
  }, [authBase, token, username, remoteHost, recovered]);

  const profile = result.profile;
  const followState = profile?.viewerFollowState;

  // Reloaded when the viewer's follow changes: approved followers also see followers-only works. Their boosts are
  // mixed in, placed by when they boosted.
  const paged = usePagedPosts(remoteHost ? null : `${authBase}/images/user/${encodeURIComponent(username)}?boosts=true`, { token, pageSize: 30, reloadKey: followState });
  const posts = paged.loading ? [] : paged.items;

  // One address per person: /devuser and /@DevUser both settle on /@devuser.
  useEffect(() => {
    if (profile && handle !== `@${profile.username}`) navigate(`/@${profile.username}`, { replace: true });
  }, [profile, handle, navigate]);

  useEffect(() => {
    if (!profile) return undefined;
    const previous = document.title;
    document.title = `${profile.displayName} (${profile.handle}) · ${siteName}`;
    return () => { document.title = previous; };
  }, [profile, siteName]);

  if (remoteHost) {
    return <RemoteAccount username={username} remoteHost={remoteHost} token={token} />;
  }

  if (result.status === 'loading') {
    return <Message title={`@${username}`}><p className="profile-login-empty__text">Loading…</p></Message>;
  }

  if (result.status !== 'ready') {
    return (
      <Message title={`@${username}`}>
        <p className="profile-login-empty__text">{result.error || `There’s no one called @${username} here.`}</p>
        <Link className="btn" to="/explore">Explore</Link>
      </Message>
    );
  }

  return (
    <main>
      <div className="topbar">
        <span className="topbar__title"><EmojiText text={profile.displayName} emojis={profile.emojis} /></span>
      </div>

      <div className="profile-x-wrap">
        <ProfileHeader
          profile={profile}
          actions={profile.isSelf ? (
            <Link className="btn" to="/profile?tab=settings">
              <svg aria-hidden="true"><use href="#i-settings" /></svg>
              Edit profile
            </Link>
          ) : token ? (
            <FollowButton
              token={token}
              handle={profile.handle}
              state={profile.viewerFollowState || 'none'}
              onChange={state => setResult(current => ({
                ...current,
                profile: {
                  ...current.profile,
                  viewerFollowState: state,
                  followers: current.profile.followers + (state === 'following' ? 1 : 0) - (current.profile.viewerFollowState === 'following' ? 1 : 0),
                },
              }))}
            />
          ) : (
            <button className="btn btn--primary" type="button" aria-expanded={followOpen} onClick={() => setFollowOpen(open => !open)}>
              <svg aria-hidden="true"><use href="#i-plus" /></svg>
              Follow
            </button>
          )}
        >
          {followOpen && !profile.isSelf && <RemoteFollowPanel profile={profile} />}
        </ProfileHeader>

        <div className="profile-tabs" role="tablist" aria-label="Profile sections">
          {['Posts', 'Albums'].map(name => (
            <button key={name} type="button" role="tab" className={tab === name ? 'is-active' : ''} aria-selected={tab === name} onClick={() => setTab(name)}>
              {name}
            </button>
          ))}
        </div>

        {tab === 'Posts' ? (
          <section role="tabpanel" aria-label={`${profile.displayName}’s gallery`}>
            {posts.length === 0
              ? <div className="profile-panel-empty">No public images yet.</div>
              : <GalleryWall posts={posts} token={token} showVisibility={profile.isSelf || followState === 'following'} />}
            <LoadMore paged={paged} />
          </section>
        ) : (
          <section role="tabpanel" aria-label={`${profile.displayName}’s albums`}>
            <ProfileAlbums key={followState} username={profile.username} token={token} isSelf={profile.isSelf} />
          </section>
        )}
      </div>
    </main>
  );
}
