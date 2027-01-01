import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { listActivity } from '../api/activity';
import { Avatar } from './Avatar';
import { EmojiText } from './EmojiText';
import { ago } from './PostComments';
import { formatDate } from '../utils/dates';

const VERBS = {
  follow: 'followed you',
  followRequest: 'asked to follow you',
  like: 'appreciated',
  boost: 'boosted',
  comment: 'commented on',
};

// Local people open their page here; remote people open theirs on their own server.
function PersonLink({ account }) {
  const name = <EmojiText text={account.displayName} emojis={account.emojis} />;
  return account.remote
    ? <a href={account.profileUrl} target="_blank" rel="noreferrer noopener" title={account.handle}>{name}</a>
    : <Link to={account.profileUrl} title={account.handle}>{name}</Link>;
}

// The profile owner's latest follows and responses to their posts, shown beside their profile header.
export function RecentActivity({ token }) {
  const [items, setItems] = useState(null);
  const [error, setError] = useState('');

  useEffect(() => {
    let mounted = true;
    listActivity(token)
      .then(rows => { if (mounted) setItems(rows); })
      .catch(err => { if (mounted) setError(err.message); });
    return () => { mounted = false; };
  }, [token]);

  return (
    <aside className="recent-activity" aria-labelledby="recent-activity-title">
      <h2 className="eyebrow" id="recent-activity-title">Recent activity</h2>
      {error && <p className="recent-activity__empty">{error}</p>}
      {!error && !items && <p className="recent-activity__empty">Loading…</p>}
      {items?.length === 0 && <p className="recent-activity__empty">Nothing yet. Follows, appreciations, boosts and comments show up here.</p>}
      {items?.length > 0 && (
        <ul className="recent-activity__list">
          {items.map((item, index) => (
            <li key={`${item.kind}-${item.at}-${index}`} className="recent-activity__item">
              <Avatar username={item.account.handle.replace(/^@/, '')} src={item.account.avatarUrl} />
              <div className="recent-activity__body">
                <p>
                  <PersonLink account={item.account} /> {VERBS[item.kind]}
                  {item.post && (
                    <>
                      {' '}
                      <Link to={`/photo/${item.post.id}`}>{item.post.caption ? <>“<EmojiText text={item.post.caption} emojis={item.post.emojis} />”</> : 'your photo'}</Link>
                    </>
                  )}
                </p>
                {item.comment && (
                  <p className="recent-activity__quote">
                    <EmojiText text={item.comment.contentWarning ? `Content warning: ${item.comment.contentWarning}` : item.comment.text} emojis={item.comment.emojis} />
                  </p>
                )}
              </div>
              <time dateTime={item.at} title={formatDate(item.at)}>{ago(item.at)}</time>
            </li>
          ))}
        </ul>
      )}
    </aside>
  );
}
