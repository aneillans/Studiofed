import { useCallback, useEffect, useMemo, useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { useAuth, getAuthBase } from '../contexts/AuthContext';
import { AccountLoading } from '../components/SessionNotice';
import { GalleryWall } from '../components/GalleryWall';
import { ProfileHeader } from '../components/ProfileHeader';
import { FollowingPanel } from '../components/FollowingPanel';
import { RecentActivity } from '../components/RecentActivity';
import { MAX_BIO_LENGTH, MAX_DISPLAY_NAME_LENGTH } from '../config/profileOptions';
import { LicensePicker } from '../components/PostFields';
import { WatermarkSettings } from '../components/WatermarkSettings';
import { InvitesPanel } from '../components/InvitesPanel';
import { EmailChange } from '../components/EmailChange';
import { PasswordChange } from '../components/PasswordChange';
import { TwoFactorSettings } from '../components/TwoFactorSettings';
import { AccountDeletion } from '../components/AccountDeletion';
import { AccountMove } from '../components/AccountMove';
import { AuthorisedApps } from '../components/AuthorisedApps';
import { ProfileAlbums } from '../components/ProfileAlbums';
import { Avatar } from '../components/Avatar';
import { EmojiButton } from '../components/EmojiButton';
import { EmojiText } from '../components/EmojiText';
import { LoadMore } from '../components/LoadMore';
import { usePagedPosts } from '../hooks/usePagedPosts';
import { useReloadOnRecovery } from '../hooks/useReloadOnRecovery';
import { DEFAULT_LICENSE } from '../config/licenses';
import '../styles/profile-page.css';

const TABS = ['Gallery', 'Albums', 'Settings', 'Followers', 'Following'];
const TAB_PARAMS = { albums: 'Albums', settings: 'Settings', followers: 'Followers', following: 'Following' };

// The settings form's fields, from the profile the API sends.
function settingsFrom(data) {
  return {
    displayName: data.displayName || '',
    summary: data.summary || '',
    manuallyApprovesFollowers: Boolean(data.manuallyApprovesFollowers),
    showSensitiveMedia: Boolean(data.showSensitiveMedia),
    expandContentWarnings: Boolean(data.expandContentWarnings),
    autoPlayAnimations: Boolean(data.autoPlayAnimations),
    markSensitiveByDefault: Boolean(data.markSensitiveByDefault),
    defaultLicense: data.defaultLicense || DEFAULT_LICENSE,
    watermarkLicense: data.watermarkLicense !== false,
    watermarkHandle: Boolean(data.watermarkHandle),
    watermarkPosition: data.watermarkPosition || 'bottom-right',
    watermarkStyle: data.watermarkStyle || 'strip',
    watermarkSize: data.watermarkSize || 'medium',
  };
}

export function ProfilePage() {
  const { user, token, sessionPending, logout, updateProfile, updateProfileImage, updateProfileHeader } = useAuth();
  const navigate = useNavigate();
  const [searchParams] = useSearchParams();
  const authBase = useMemo(() => getAuthBase(), []);

  const [activeTab, setActiveTab] = useState(() => TAB_PARAMS[searchParams.get('tab')] || 'Gallery');
  const [publicProfile, setPublicProfile] = useState(null);
  const [profileVersion, setProfileVersion] = useState(0);
  const [settings, setSettings] = useState(null);
  const [pendingImage, setPendingImage] = useState(null);
  const [profileSaving, setProfileSaving] = useState(false);
  const [profileError, setProfileError] = useState('');
  const [profileMessage, setProfileMessage] = useState('');

  const [followers, setFollowers] = useState([]);
  const [followersLoading, setFollowersLoading] = useState(false);
  const [followersError, setFollowersError] = useState('');
  const [followActionId, setFollowActionId] = useState('');

  const paged = usePagedPosts(user ? `${authBase}/images/user/${encodeURIComponent(user.username)}` : null, { token, pageSize: 30 });
  const { items: images, loading } = paged;

  // The header shows what visitors see on /@username, counted as the owner (every post).
  useEffect(() => {
    if (!user) return undefined;
    let mounted = true;
    fetch(`${authBase}/users/${encodeURIComponent(user.username)}`, { headers: { Authorization: `Bearer ${token}` } })
      .then(response => (response.ok ? response.json() : null))
      .then(data => { if (mounted) setPublicProfile(data); })
      .catch(() => {});
    return () => { mounted = false; };
  }, [user, authBase, token, profileVersion]);

  // Once per account, not each time its details change, which would replace edits that haven't been saved.
  const userId = user?.id;
  const [settingsFailed, setSettingsFailed] = useState(false);
  const recovered = useReloadOnRecovery(settingsFailed);
  useEffect(() => {
    if (!userId) return undefined;
    let mounted = true;
    fetch(`${authBase}/profile`, { headers: { Authorization: `Bearer ${token}` } })
      .then(response => (response.ok ? response.json() : Promise.reject(new Error(`API returned ${response.status}`))))
      .then(data => {
        if (!mounted) return;
        setSettings(settingsFrom(data));
        setSettingsFailed(false);
      })
      .catch(() => { if (mounted) setSettingsFailed(true); });
    return () => { mounted = false; };
  }, [userId, authBase, token, recovered]);

  const fetchFollowers = useCallback(async () => {
    const response = await fetch(`${authBase}/profile/followers`, { headers: { Authorization: `Bearer ${token}` } });
    if (!response.ok) {
      const payload = await response.json().catch(() => ({}));
      throw new Error(payload.error || 'Failed to load followers.');
    }
    return response.json();
  }, [authBase, token]);

  // Loaded up front so the tab can say how many requests are waiting.
  useEffect(() => {
    if (!user) return;
    let mounted = true;
    setFollowersLoading(true);
    setFollowersError('');

    fetchFollowers()
      .then(rows => {
        if (mounted) setFollowers(rows);
      })
      .catch(error => {
        if (mounted) setFollowersError(error.message);
      })
      .finally(() => {
        if (mounted) setFollowersLoading(false);
      });

    return () => {
      mounted = false;
    };
  }, [fetchFollowers, user]);

  function handleLogout() {
    logout();
    navigate('/');
  }

  async function handleProfileSave(event) {
    event.preventDefault();
    setProfileSaving(true);
    setProfileError('');
    setProfileMessage('');

    const wasManual = publicProfile?.manuallyApprovesFollowers;
    try {
      const saved = settingsFrom(await updateProfile(settings));
      // Shows each field as the server kept it (trimmed, say), except any changed again while saving.
      setSettings(current => Object.fromEntries(Object.entries(current).map(([field, value]) => [field, value === settings[field] ? saved[field] : value])));
      setProfileVersion(v => v + 1);
      const requests = n => `${n} waiting ${n === 1 ? 'request' : 'requests'}`;
      let message = 'Profile saved.';
      if (wasManual && !settings.manuallyApprovesFollowers && pendingCount > 0) {
        // The server doesn't accept them all: those from accounts it limits go on waiting.
        const rows = await fetchFollowers().catch(() => null);
        if (rows) {
          setFollowers(rows);
          const left = rows.filter(row => row.pending).length;
          const accepted = Math.max(0, pendingCount - left);
          if (accepted > 0) message += ` ${requests(accepted)} ${accepted === 1 ? 'was' : 'were'} accepted.`;
          if (left > 0) message += ` ${requests(left)} from accounts this server restricts still ${left === 1 ? 'needs' : 'need'} your answer.`;
        } else {
          message += ' Reload the page to see which waiting requests were accepted.';
        }
      }
      setProfileMessage(message);
    } catch (error) {
      setProfileError(error.message || 'Could not save your profile.');
    } finally {
      setProfileSaving(false);
    }
  }

  async function handleImageUpload(event) {
    event.preventDefault();
    if (!pendingImage) {
      setProfileError('Choose an image first.');
      return;
    }

    setProfileSaving(true);
    setProfileError('');
    setProfileMessage('');

    try {
      await updateProfileImage(pendingImage);
      setPendingImage(null);
      setProfileVersion(v => v + 1);
      setProfileMessage('Profile image updated.');
    } catch (error) {
      setProfileError(error.message || 'Could not update image.');
    } finally {
      setProfileSaving(false);
    }
  }

  const [pendingHeader, setPendingHeader] = useState(null);

  // Uploads the chosen header, or removes the current one when `remove` is set.
  async function handleHeader(event, remove = false) {
    event.preventDefault();
    if (!remove && !pendingHeader) {
      setProfileError('Choose an image first.');
      return;
    }

    setProfileSaving(true);
    setProfileError('');
    setProfileMessage('');

    try {
      await updateProfileHeader(remove ? null : pendingHeader);
      setPendingHeader(null);
      event.target.closest('form')?.reset();
      setProfileVersion(v => v + 1);
      setProfileMessage(remove ? 'Header removed.' : 'Header updated.');
    } catch (error) {
      setProfileError(error.message || 'Could not update the header.');
    } finally {
      setProfileSaving(false);
    }
  }

  // The follower whose removal is waiting for a second click.
  const [removingId, setRemovingId] = useState(null);

  async function handleFollowAction(id, action) {
    setFollowActionId(id);
    setFollowersError('');

    try {
      const response = await fetch(`${authBase}/profile/follows/${id}/${action}`, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          Authorization: `Bearer ${token}`,
        },
        body: JSON.stringify({ reason: action === 'reject' ? 'Declined by user.' : null }),
      });

      if (!response.ok) {
        const payload = await response.json().catch(() => ({}));
        throw new Error(payload.error || 'Could not update follow request.');
      }

      setFollowers(rows => rows.map(row => {
        if (row.id !== id) return row;
        if (action === 'approve') {
          return { ...row, approved: true, rejected: false, pending: false };
        }

        return { ...row, approved: false, rejected: true, pending: false };
      }));
    } catch (error) {
      setFollowersError(error.message || 'Could not update follow request.');
    } finally {
      setFollowActionId('');
    }
  }

  // A remote follower's handle, guessed from their actor address (https://host/users/name → @name@host).
  function followerActorName(actorId) {
    if (!actorId) return 'Unknown actor';
    try {
      const url = new URL(actorId);
      const segments = url.pathname.split('/').filter(Boolean);
      const name = (segments[segments.length - 1] || '').replace(/^@/, '');
      return name ? `@${name}@${url.hostname}` : url.hostname;
    } catch {
      return actorId;
    }
  }

  const pendingCount = followers.filter(row => row.pending).length;
  const setField = field => event => {
    const value = event.target.type === 'checkbox' ? event.target.checked : event.target.value;
    setSettings(current => ({ ...current, [field]: value }));
  };

  if (!user) {
    return (
      <main>
        <div className="topbar">
          <span className="topbar__title">Profile</span>
        </div>
        {sessionPending ? <AccountLoading /> : (
          <div className="profile-login-empty">
            <p className="profile-login-empty__text">
              Sign in to view your profile and gallery.
            </p>
            <Link className="btn btn--primary" to="/auth">Sign in</Link>
          </div>
        )}
      </main>
    );
  }

  return (
    <main>
      <div className="topbar">
        <span className="topbar__title">@{user.username}</span>
        <div className="topbar__actions">
          <button className="icon-btn" type="button" aria-label="Sign out" title="Sign out" onClick={handleLogout}>
            <svg aria-hidden="true"><use href="#i-log-out" /></svg>
          </button>
        </div>
      </div>

      <div className="profile-x-wrap">
        {publicProfile && (
          <ProfileHeader
            profile={publicProfile}
            aside={<RecentActivity token={token} />}
            actions={(
              <>
                <Link className="btn btn--primary" to="/upload">
                  <svg aria-hidden="true"><use href="#i-plus" /></svg>
                  New work
                </Link>
                <Link className="btn" to={`/@${user.username}`}>
                  <svg aria-hidden="true"><use href="#i-user" /></svg>
                  View public profile
                </Link>
              </>
            )}
          />
        )}

        {/* Tabs */}
        <div className="profile-tabs" role="tablist" aria-label="Profile sections">
          {TABS.map(tab => (
            <button
              key={tab}
              type="button"
              role="tab"
              className={activeTab === tab ? 'is-active' : ''}
              aria-selected={activeTab === tab}
              onClick={() => setActiveTab(tab)}
            >
              {tab}
              {tab === 'Followers' && pendingCount > 0 && <span className="profile-tabs__badge">{pendingCount} waiting</span>}
            </button>
          ))}
        </div>

        {/* Gallery panel */}
        {activeTab === 'Gallery' && (
          <section role="tabpanel" aria-label="Gallery">
            {loading && (
              <div className="profile-panel-empty">
                Loading…
              </div>
            )}
            {!loading && images.length === 0 && (
              <div className="profile-panel-empty">
                No images published yet.{' '}
                <Link className="profile-inline-link" to="/upload">Publish your first.</Link>
              </div>
            )}
            {images.length > 0 && <GalleryWall posts={images} token={token} showVisibility />}
            {!loading && <LoadMore paged={paged} />}
          </section>
        )}

        {activeTab === 'Albums' && (
          <section role="tabpanel" aria-label="Albums">
            <ProfileAlbums username={user.username} token={token} isSelf />
          </section>
        )}

        {activeTab === 'Settings' && (
          <section role="tabpanel" aria-label="Settings">
            <div className="profile-x-about stack stack--lg">
              {profileError && <div className="auth-error">{profileError}</div>}
              {profileMessage && <div className="auth-message" role="status">{profileMessage}</div>}

              {!settings && <div className="profile-panel-empty">Loading…</div>}
              {settings && (
                <form className="stack stack--md" onSubmit={handleProfileSave}>
                  <span className="eyebrow">Profile</span>
                  <div className="field">
                    <label htmlFor="profile-display-name">Display name</label>
                    <input
                      className="input"
                      id="profile-display-name"
                      maxLength={MAX_DISPLAY_NAME_LENGTH}
                      placeholder={user.username}
                      value={settings.displayName}
                      onChange={setField('displayName')}
                    />
                    <EmojiButton inputId="profile-display-name" value={settings.displayName} onChange={text => setSettings(s => ({ ...s, displayName: text }))} maxLength={MAX_DISPLAY_NAME_LENGTH} />
                    <span className="field-hint">Shown on your profile and on other servers. Leave it empty to use @{user.username}.</span>
                  </div>
                  <div className="field">
                    <label htmlFor="profile-bio">Bio</label>
                    <textarea
                      className="input"
                      id="profile-bio"
                      rows={4}
                      maxLength={MAX_BIO_LENGTH}
                      value={settings.summary}
                      onChange={setField('summary')}
                    />
                    <div className="field__foot">
                      <EmojiButton inputId="profile-bio" value={settings.summary} onChange={text => setSettings(s => ({ ...s, summary: text }))} maxLength={MAX_BIO_LENGTH} />
                      <span className="char-count">{settings.summary.length} / {MAX_BIO_LENGTH}</span>
                    </div>
                  </div>

                  <span className="eyebrow">Followers</span>
                  <label className="profile-toggle" htmlFor="profile-manual-approval">
                    <input
                      id="profile-manual-approval"
                      type="checkbox"
                      checked={settings.manuallyApprovesFollowers}
                      onChange={setField('manuallyApprovesFollowers')}
                    />
                    <span>
                      <strong>Approve new followers</strong>
                      <span className="field-hint">
                        People who follow you send a request that you accept or decline on the Followers tab, and your profile shows a lock.
                        {' '}Who can see each post is still set per post.
                        {!settings.manuallyApprovesFollowers && publicProfile?.manuallyApprovesFollowers && pendingCount > 0
                          && ` Turning this off accepts the ${pendingCount} ${pendingCount === 1 ? 'request' : 'requests'} waiting now, except from accounts this server restricts.`}
                      </span>
                    </span>
                  </label>

                  <span className="eyebrow">Sensitive content</span>
                  <label className="profile-toggle" htmlFor="profile-show-sensitive">
                    <input
                      id="profile-show-sensitive"
                      type="checkbox"
                      checked={settings.showSensitiveMedia}
                      onChange={setField('showSensitiveMedia')}
                    />
                    <span>
                      <strong>Show photos marked sensitive</strong>
                      <span className="field-hint">Without a blur cover. Posts behind a content warning stay closed unless you turn on the next option.</span>
                    </span>
                  </label>
                  <label className="profile-toggle" htmlFor="profile-expand-warnings">
                    <input
                      id="profile-expand-warnings"
                      type="checkbox"
                      checked={settings.expandContentWarnings}
                      onChange={setField('expandContentWarnings')}
                    />
                    <span>
                      <strong>Always open content warnings</strong>
                      <span className="field-hint">Show captions and comments behind a content warning straight away, with the warning above them.</span>
                    </span>
                  </label>
                  <label className="profile-toggle" htmlFor="profile-autoplay">
                    <input
                      id="profile-autoplay"
                      type="checkbox"
                      checked={settings.autoPlayAnimations}
                      onChange={setField('autoPlayAnimations')}
                    />
                    <span>
                      <strong>Play animated images automatically</strong>
                      <span className="field-hint">Otherwise they move when you hover over them or press play. Your device's reduce-motion setting keeps them still either way.</span>
                    </span>
                  </label>
                  <label className="profile-toggle" htmlFor="profile-mark-sensitive">
                    <input
                      id="profile-mark-sensitive"
                      type="checkbox"
                      checked={settings.markSensitiveByDefault}
                      onChange={setField('markSensitiveByDefault')}
                    />
                    <span>
                      <strong>Mark my posts sensitive by default</strong>
                      <span className="field-hint">New posts start with &ldquo;Mark as sensitive&rdquo; ticked. You can still change it on each post.</span>
                    </span>
                  </label>

                  <span className="eyebrow">Licence and watermark</span>
                  <LicensePicker
                    id="profile-default-license"
                    value={settings.defaultLicense}
                    onChange={value => setSettings(current => ({ ...current, defaultLicense: value }))}
                  />
                  <label className="profile-toggle" htmlFor="profile-watermark-license">
                    <input
                      id="profile-watermark-license"
                      type="checkbox"
                      checked={settings.watermarkLicense}
                      onChange={setField('watermarkLicense')}
                    />
                    <span>
                      <strong>Watermark the licence</strong>
                      <span className="field-hint">Each post&rsquo;s licence is written along the bottom of its photos. Your uploads are kept unmarked.</span>
                    </span>
                  </label>
                  <label className="profile-toggle" htmlFor="profile-watermark-handle">
                    <input
                      id="profile-watermark-handle"
                      type="checkbox"
                      checked={settings.watermarkHandle}
                      onChange={setField('watermarkHandle')}
                    />
                    <span>
                      <strong>Watermark my handle</strong>
                      <span className="field-hint">Adds your full handle to the watermark, before the licence.</span>
                    </span>
                  </label>
                  <WatermarkSettings
                    settings={settings}
                    username={user?.username}
                    onChange={(field, value) => setSettings(current => ({ ...current, [field]: value }))}
                  />
                  <span className="field-hint">Watermark changes apply to all your photos. Their old watermarked copies are deleted and new ones made, which can take a few minutes.</span>

                  <button className="btn btn--primary" type="submit" disabled={profileSaving}>
                    {profileSaving ? 'Saving…' : 'Save profile'}
                  </button>
                </form>
              )}

              <form className="stack stack--md" onSubmit={handleImageUpload}>
                <span className="eyebrow">Profile picture</span>
                <div className="field">
                  <label htmlFor="profile-image">Image file</label>
                  <input
                    className="input"
                    id="profile-image"
                    type="file"
                    accept="image/*"
                    onChange={event => setPendingImage(event.target.files?.[0] || null)}
                  />
                </div>
                <button className="btn" type="submit" disabled={profileSaving || !pendingImage}>
                  {profileSaving ? 'Uploading…' : 'Upload picture'}
                </button>
              </form>

              <form className="stack stack--md" onSubmit={event => handleHeader(event)}>
                <span className="eyebrow">Header</span>
                <div className="field">
                  <label htmlFor="profile-header">Image file</label>
                  <input
                    className="input"
                    id="profile-header"
                    type="file"
                    accept="image/*"
                    onChange={event => setPendingHeader(event.target.files?.[0] || null)}
                  />
                  <span className="field-hint">Shown across the top of your profile, here and in Mastodon apps. Wide pictures work best (3:1, such as 1500×500).</span>
                </div>
                <div className="row">
                  <button className="btn" type="submit" disabled={profileSaving || !pendingHeader}>
                    {profileSaving ? 'Uploading…' : 'Upload header'}
                  </button>
                  {user?.headerUrl && (
                    <button className="btn" type="button" disabled={profileSaving} onClick={event => handleHeader(event, true)}>
                      Remove header
                    </button>
                  )}
                </div>
              </form>

              <EmailChange />

              <PasswordChange />

              <TwoFactorSettings />

              <InvitesPanel />

              <AuthorisedApps />

              <AccountMove />

              <AccountDeletion />
            </div>
          </section>
        )}

        {activeTab === 'Followers' && (
          <section role="tabpanel" aria-label="Followers">
            <div className="stack stack--md profile-followers-panel">
              {followersError && <div className="auth-error">{followersError}</div>}
              {followersLoading && <div className="profile-panel-empty">Loading followers…</div>}
              {!followersLoading && followers.length === 0 && (
                <div className="profile-panel-empty">No followers yet.</div>
              )}

              {!followersLoading && followers.map(row => (
                <article key={row.id} className="profile-follower-card">
                  <Avatar username={row.localUsername || (row.remoteHandle || followerActorName(row.remoteActorId)).replace(/^@/, '')} src={row.localAvatarUrl || row.remoteAvatarUrl} />
                  <div className="profile-follower-card__body">
                    {row.localUsername ? (
                      <>
                        <Link className="profile-follower-card__name" to={`/@${row.localUsername}`}><EmojiText text={row.localDisplayName} emojis={row.emojis} /></Link>
                        <span className="profile-inline-link">@{row.localUsername}</span>
                      </>
                    ) : (
                      <>
                        {/* The handle from the actor itself when known: its URL may hold an id, not a name. */}
                        <a className="profile-follower-card__name" href={row.remoteProfileUrl || row.remoteActorId} target="_blank" rel="noreferrer noopener">
                          <EmojiText text={row.remoteDisplayName || row.remoteHandle || followerActorName(row.remoteActorId)} emojis={row.emojis} />
                        </a>
                        {row.remoteDisplayName && row.remoteHandle && <span className="profile-inline-link">{row.remoteHandle}</span>}
                      </>
                    )}
                    <div className="profile-follower-card__status">
                      {row.pending ? 'Pending request' : row.approved ? 'Follows you' : 'Declined or removed'}
                    </div>
                  </div>
                  {row.approved && (
                    <div className="profile-follower-card__actions">
                      {removingId === row.id ? (
                        <>
                          <button className="btn btn--sm btn--danger" type="button" disabled={followActionId === row.id}
                            onClick={() => { setRemovingId(null); handleFollowAction(row.id, 'reject'); }}>
                            Remove follower
                          </button>
                          <button className="btn btn--sm" type="button" onClick={() => setRemovingId(null)}>Keep</button>
                        </>
                      ) : (
                        <button className="btn btn--sm" type="button" onClick={() => setRemovingId(row.id)}>Remove</button>
                      )}
                    </div>
                  )}
                  {row.pending && (
                    <div className="profile-follower-card__actions">
                      <button
                        className="btn btn--sm btn--primary"
                        type="button"
                        disabled={followActionId === row.id}
                        onClick={() => handleFollowAction(row.id, 'approve')}
                      >
                        Accept
                      </button>
                      <button
                        className="btn btn--sm"
                        type="button"
                        disabled={followActionId === row.id}
                        onClick={() => handleFollowAction(row.id, 'reject')}
                      >
                        Decline
                      </button>
                    </div>
                  )}
                </article>
              ))}
            </div>
          </section>
        )}

        {activeTab === 'Following' && (
          <section role="tabpanel" aria-label="Following">
            <FollowingPanel token={token} onChange={() => setProfileVersion(version => version + 1)} />
          </section>
        )}
      </div>
    </main>
  );
}
