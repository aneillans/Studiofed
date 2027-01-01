import { useEffect, useState } from 'react';
import { Link, Navigate, useLocation, useNavigate, useParams } from 'react-router-dom';
import { useAuth } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { request } from '../api/request';
import { getStored, setStored } from '../storage';
import { GalleryWall } from '../components/GalleryWall';
import { LoadError } from '../components/LoadError';
import { LoadMore } from '../components/LoadMore';
import { SectionNav } from '../components/SectionNav';
import { useSection } from '../hooks/useSection';
import { usePagedPosts } from '../hooks/usePagedPosts';
import { useResource } from '../hooks/useResource';
import { useReloadOnRecovery } from '../hooks/useReloadOnRecovery';
import { ProfileHeader } from '../components/ProfileHeader';
import { FollowButton } from '../components/FollowButton';
import { AccountCard } from '../components/AccountCard';
import { EmojiText } from '../components/EmojiText';
import { lookupAccount } from '../api/follows';
import { ProfileAlbums } from '../components/ProfileAlbums';
import '../styles/profile-page.css';

const SECTIONS = [{ id: 'posts', label: 'Posts' }, { id: 'albums', label: 'Albums' }];
const SECTION_IDS = SECTIONS.map(x => x.id);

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
  const [server, setServer] = useState(() => getStored(HOME_SERVER_KEY) || '');
  const [error, setError] = useState('');

  function submit(event) {
    event.preventDefault();
    const host = serverHost(server);
    if (!host) {
      setError('Enter your server’s address, like mastodon.social.');
      return;
    }
    setStored(HOME_SERVER_KEY, host);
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
  const [tries, setTries] = useState(0);
  const following = result.account?.state === 'following';
  const recovered = useReloadOnRecovery(result.status === 'error');

  // Posts kept here: since someone on this server followed them, or that someone they follow boosted. Reloaded when
  // the viewer's follow changes, since followers see followers-only posts too.
  const paged = usePagedPosts(`/remote-posts?handle=${encodeURIComponent(`${username}@${remoteHost}`)}`, { token, pageSize: 24, reloadKey: following });
  const shownPosts = paged.items;

  useEffect(() => {
    if (!token) return undefined;
    let mounted = true;
    setResult({ status: 'loading', account: null, error: '' });
    lookupAccount(token, handle)
      .then(account => { if (mounted) setResult({ status: 'ready', account, error: '' }); })
      .catch(error => { if (mounted) setResult({ status: 'error', account: null, error }); });
    return () => { mounted = false; };
  }, [token, handle, recovered, tries]);

  // A handle on this server (people sometimes type the full form) belongs on its own page.
  if (result.account?.kind === 'local') {
    return <Navigate to={result.account.profileUrl} replace />;
  }

  const gallery = shownPosts.length === 0 ? paged.error && (
    <LoadError error={paged.error} onRetry={paged.reload}>The posts kept here couldn’t be loaded.</LoadError>
  ) : (
    <section className="remote-gallery" aria-label={`Posts from ${handle}`}>
      <GalleryWall posts={shownPosts} token={token} />
      {!paged.loading && <LoadMore paged={paged} />}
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
      {result.status === 'error' && (result.error.status === 404
        ? <p className="profile-login-empty__text">{result.error.message}</p>
        : <LoadError error={result.error} onRetry={() => setTries(n => n + 1)}>{handle} couldn’t be looked up.</LoadError>)}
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
  const [username, remoteHost] = handle.replace(/^@/, '').split('@');
  const { status, data: profile, error, reload, setData: setProfile } = useResource(
    remoteHost ? null : `${token} ${username}`,
    signal => request(`/users/${encodeURIComponent(username)}`, { token, signal }),
  );
  const [followOpen, setFollowOpen] = useState(false);
  const section = useSection(SECTION_IDS);
  const { search } = useLocation();

  useEffect(() => { setFollowOpen(false); }, [username]);

  const followState = profile?.viewerFollowState;

  // Reloaded when the viewer's follow changes: approved followers also see followers-only works. Their boosts are
  // mixed in, placed by when they boosted.
  const paged = usePagedPosts(remoteHost ? null : `/images/user/${encodeURIComponent(username)}?boosts=true`, { token, pageSize: 30, reloadKey: followState });

  // One address per person: /devuser and /@DevUser both settle on /@devuser.
  useEffect(() => {
    if (profile && handle !== `@${profile.username}`) navigate(`/@${profile.username}${search}`, { replace: true });
  }, [profile, handle, search, navigate]);

  useEffect(() => {
    if (!profile) return undefined;
    const previous = document.title;
    document.title = `${profile.displayName} (${profile.handle}) · ${siteName}`;
    return () => { document.title = previous; };
  }, [profile, siteName]);

  if (remoteHost) {
    return <RemoteAccount username={username} remoteHost={remoteHost} token={token} />;
  }

  if (status === 'loading') {
    return <Message title={`@${username}`}><p className="profile-login-empty__text">Loading…</p></Message>;
  }

  if (status === 'failed') {
    return <Message title={`@${username}`}><LoadError error={error} onRetry={reload}>This profile couldn’t be loaded.</LoadError></Message>;
  }

  if (!profile) {
    return (
      <Message title={`@${username}`}>
        <p className="profile-login-empty__text">There’s no one called @{username} here.</p>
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
              onChange={state => setProfile(current => ({
                ...current,
                viewerFollowState: state,
                followers: current.followers + (state === 'following' ? 1 : 0) - (current.viewerFollowState === 'following' ? 1 : 0),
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

        <SectionNav label="Profile sections" current={section} sections={SECTIONS} />

        {section === 'posts' ? (
          <section>
            <h2 className="sr-only">Posts</h2>
            {paged.items.length > 0
              ? <GalleryWall posts={paged.items} token={token} showVisibility={profile.isSelf || followState === 'following'} />
              : paged.loading
                ? <div className="profile-panel-empty">Loading…</div>
                : paged.error
                  ? <LoadError error={paged.error} onRetry={paged.reload}>Their photos couldn’t be loaded.</LoadError>
                  : <div className="profile-panel-empty">No public images yet.</div>}
            {!paged.loading && <LoadMore paged={paged} />}
          </section>
        ) : (
          <section>
            <h2 className="sr-only">Albums</h2>
            <ProfileAlbums key={followState} username={profile.username} token={token} isSelf={profile.isSelf} />
          </section>
        )}
      </div>
    </main>
  );
}
