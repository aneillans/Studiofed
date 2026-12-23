import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { resolveMediaUrl } from '../contexts/AuthContext';
import { EmojiText } from './EmojiText';
import { LinkedText } from './LinkedText';
import { AVATAR_DECORATOR_CLASSES, getDecoratorClassBySeed } from '../config/photoPresentation';

function joined(value) {
  return value ? new Date(value).toLocaleDateString(undefined, { month: 'long', year: 'numeric' }) : '';
}

// The top of a profile: the header picture across the top when there is one, then picture, name, handle, bio and counts. `actions` sit under the counts and
// `children` below them (the remote-follow panel, for one). `aside` fills the space to the right.
export function ProfileHeader({ profile, actions, children, aside }) {
  const [copied, setCopied] = useState(false);

  useEffect(() => {
    if (!copied) return undefined;
    const timer = setTimeout(() => setCopied(false), 2000);
    return () => clearTimeout(timer);
  }, [copied]);

  async function copyHandle() {
    try {
      await navigator.clipboard.writeText(profile.handle);
      setCopied(true);
    } catch {
      setCopied(false);
    }
  }

  return (
    <>
    {profile.headerUrl && (
      <div className="profile-banner reveal">
        <img className="profile-banner__image" src={resolveMediaUrl(profile.headerUrl)} alt="" />
      </div>
    )}
    <header className="profile-head reveal">
      {profile.avatarUrl
        ? <img className="profile-head__avatar-image" src={resolveMediaUrl(profile.avatarUrl)} alt="" />
        : <span className={`profile-head__avatar ${getDecoratorClassBySeed(profile.username, AVATAR_DECORATOR_CLASSES)}`} aria-hidden="true" />}
      <div className="profile-head__body">
        <h1 className="profile-head__name">
          <EmojiText text={profile.displayName} emojis={profile.emojis} />
          {profile.manuallyApprovesFollowers && (
            <svg className="profile-head__lock" aria-label="Approves followers" role="img"><title>Approves followers</title><use href="#i-lock" /></svg>
          )}
        </h1>
        <div className="profile-head__handle">
          <span>{profile.handle}</span>
          <button className="icon-btn icon-btn--sm" type="button" onClick={copyHandle} aria-label={`Copy ${profile.handle}`} title="Copy handle">
            <svg aria-hidden="true"><use href={copied ? '#i-check' : '#i-copy'} /></svg>
          </button>
          {copied && <span className="profile-head__copied" role="status">Copied</span>}
        </div>

        {profile.movedTo && (
          <p className="profile-head__moved" role="note">
            {profile.isSelf ? 'You moved to ' : 'This account has moved to '}
            {profile.movedTo.profileUrl?.startsWith('/')
              ? <Link className="profile-inline-link" to={profile.movedTo.profileUrl}>{profile.movedTo.handle}</Link>
              : <a className="profile-inline-link" href={profile.movedTo.profileUrl} rel="noreferrer noopener">{profile.movedTo.handle}</a>}
            .
          </p>
        )}

        {profile.summary && <p className="profile-head__bio"><LinkedText text={profile.summary} emojis={profile.emojis} /></p>}

        <div className="stats">
          <div className="stat">
            <span className="stat__num">{profile.posts}</span>
            <span className="stat__label">{profile.posts === 1 ? 'Work' : 'Works'}</span>
          </div>
          <div className="stat">
            <span className="stat__num">{profile.followers}</span>
            <span className="stat__label">{profile.followers === 1 ? 'Follower' : 'Followers'}</span>
          </div>
          {typeof profile.following === 'number' && (
            <div className="stat">
              <span className="stat__num">{profile.following}</span>
              <span className="stat__label">Following</span>
            </div>
          )}
          {profile.createdUtc && (
            <div className="stat">
              <span className="stat__num stat__num--text">{joined(profile.createdUtc)}</span>
              <span className="stat__label">Joined</span>
            </div>
          )}
        </div>

        {actions && <div className="profile-head__cta">{actions}</div>}
        {children}
      </div>
      {aside}
    </header>
    </>
  );
}
