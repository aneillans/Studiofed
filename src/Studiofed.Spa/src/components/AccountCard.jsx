import { Link } from 'react-router-dom';
import { Avatar } from './Avatar';
import { EmojiText } from './EmojiText';
import { FollowButton } from './FollowButton';
import { LinkedText } from './LinkedText';

// One account from /api/follows: picture, name, handle, bio and a follow button. Local people link to their
// page here; remote people open their page on their own server.
export function AccountCard({ account, token, onChange, compact = false }) {
  const name = (
    <>
      <span className="account-card__name">
        <EmojiText text={account.displayName} emojis={account.emojis} />
        {account.manuallyApprovesFollowers && <svg className="account-card__lock" aria-label="Approves followers" role="img"><use href="#i-lock" /></svg>}
      </span>
      <span className="account-card__handle">{account.handle}</span>
    </>
  );

  return (
    <article className="account-card">
      {/* Remote pictures load from their server, without telling it which page they're on. */}
      {account.kind === 'remote' && account.avatarUrl
        ? <img className="avatar" src={account.avatarUrl} alt="" loading="lazy" decoding="async" referrerPolicy="no-referrer" />
        : <Avatar username={account.username} src={account.kind === 'local' ? account.avatarUrl : null} />}
      <div className="account-card__body">
        {account.kind === 'local'
          ? <Link className="account-card__link" to={account.profileUrl}>{name}</Link>
          : <a className="account-card__link" href={account.profileUrl} target="_blank" rel="noreferrer noopener">{name}</a>}
        {!compact && account.summary && <p className="account-card__bio"><LinkedText text={account.summary} remote={account.kind === 'remote'} emojis={account.emojis} mentions={account.mentions} /></p>}
      </div>
      {account.state && token && (
        <FollowButton token={token} handle={account.handle} state={account.state} size="sm" onChange={state => onChange?.({ ...account, state })} />
      )}
    </article>
  );
}
