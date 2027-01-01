import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { addComment, deleteComment, listComments } from '../api/comments';
import { MAX_COMMENT_LENGTH, MAX_CONTENT_WARNING_LENGTH } from '../config/postOptions';
import { useSensitive } from '../hooks/useSensitive';
import { WarningLabel, WarningNotice } from './SensitiveCover';
import { Avatar } from './Avatar';
import { EmojiButton } from './EmojiButton';
import { EmojiText } from './EmojiText';
import { LinkedText } from './LinkedText';
import { formatDate } from '../utils/dates';
import { FormMessage } from './FormMessage';

export const COMMENT_INPUT_ID = 'comment-input';

export function ago(iso) {
  const minutes = Math.floor((Date.now() - new Date(iso).getTime()) / 60000);
  if (minutes < 1) return 'just now';
  if (minutes < 60) return `${minutes}m`;
  if (minutes < 1440) return `${Math.floor(minutes / 60)}h`;
  return `${Math.floor(minutes / 1440)}d`;
}

// Local people open their page here; remote people open theirs on their own server.
function AuthorLink({ comment }) {
  const name = <span className="name"><EmojiText text={comment.displayName} emojis={comment.emojis} /></span>;
  return comment.kind === 'local'
    ? <Link className="author-link" to={comment.profileUrl} title={comment.handle}>{name}</Link>
    : <a className="author-link" href={comment.profileUrl} target="_blank" rel="noreferrer noopener" title={comment.handle}>{name}</a>;
}

// A comment's text, behind its content warning (if any) until opened, following the viewer's settings.
function CommentText({ comment }) {
  const { hideText, warning, reveal } = useSensitive(comment);
  if (hideText) return <WarningNotice className="comment__warning" warning={warning} emojis={comment.emojis} onReveal={reveal} />;
  return (
    <span className="comment__text">
      <WarningLabel warning={warning} emojis={comment.emojis} />
      <LinkedText text={comment.content} remote={comment.kind === 'remote'} emojis={comment.emojis} mentions={comment.mentions} />
    </span>
  );
}

// Who a comment can be for, widest first; a comment is never wider than its post.
const COMMENT_AUDIENCES = [
  { value: 'Public', label: 'Public', hint: 'Anyone who can see the post' },
  { value: 'Unlisted', label: 'Unlisted', hint: 'Anyone who can see the post, kept out of public timelines' },
  { value: 'FollowersOnly', label: 'Followers', hint: 'Your followers, the post\'s author and anyone you mention' },
  { value: 'Private', label: 'Mentioned only', hint: 'Only the post\'s author and anyone you mention' },
];

const AUDIENCE_PARAM = { Public: 'public', Unlisted: 'unlisted', FollowersOnly: 'followers', Private: 'private' };

// The audiences no wider than the post's. Remote posts and unknown visibilities offer them all; the server narrows.
function audiencesFor(post) {
  const widest = COMMENT_AUDIENCES.findIndex(x => x.value === post.visibility);
  return widest < 0 ? COMMENT_AUDIENCES : COMMENT_AUDIENCES.slice(widest);
}

// A post's comments, oldest first, with a box to add one. Comments by you, and any on your own post, can be removed.
export function PostComments({ post, token, user }) {
  const [comments, setComments] = useState({ postId: null, items: [] });
  const [error, setError] = useState('');
  const [draft, setDraft] = useState('');
  const [warningOpen, setWarningOpen] = useState(false);
  const [warning, setWarning] = useState('');
  // Empty means as visible as the post.
  const [audience, setAudience] = useState('');
  const [posting, setPosting] = useState(false);
  const [confirmingId, setConfirmingId] = useState(null);

  useEffect(() => {
    let mounted = true;
    setError('');
    listComments(token, post)
      .then(items => { if (mounted) setComments({ postId: post.id, items }); })
      .catch(err => { if (mounted) setError(err.message || 'Could not load comments'); });
    return () => { mounted = false; };
  }, [token, post]);

  async function submit(e) {
    e.preventDefault();
    const content = draft.trim();
    if (!content || posting) return;
    setPosting(true);
    setError('');
    try {
      const created = await addComment(token, post, content, warningOpen ? warning.trim() : '', AUDIENCE_PARAM[audience] || '');
      setComments(c => ({ ...c, items: [...c.items, created] }));
      setDraft('');
      setWarning('');
      setWarningOpen(false);
    } catch (err) {
      setError(err.message || 'Could not post the comment');
    } finally {
      setPosting(false);
    }
  }

  async function remove(id) {
    setError('');
    try {
      await deleteComment(token, id);
      setComments(c => ({ ...c, items: c.items.filter(x => x.id !== id) }));
    } catch (err) {
      setError(err.message || 'Could not remove the comment');
    } finally {
      setConfirmingId(null);
    }
  }

  const items = comments.postId === post.id ? comments.items : [];

  return (
    <div className="stack stack--sm" id="comments">
      <span className="eyebrow">COMMENTS{items.length > 0 ? ` · ${items.length}` : ''}</span>
      {items.length > 0 && (
        <ol className="comment-list">
          {items.map(comment => (
            <li key={comment.id} className="comment">
              <Avatar username={comment.username} src={comment.avatarUrl} size="sm" />
              <div className="comment__body">
                <AuthorLink comment={comment} />
                <CommentText comment={comment} />
                <div className="comment__foot">
                  <time dateTime={comment.createdUtc} title={formatDate(comment.createdUtc)}>{ago(comment.createdUtc)}</time>
                  {comment.visibility && comment.visibility !== 'Public' && (
                    <span className="comment__audience" title={COMMENT_AUDIENCES.find(x => x.value === comment.visibility)?.hint}>
                      {COMMENT_AUDIENCES.find(x => x.value === comment.visibility)?.label || comment.visibility}
                    </span>
                  )}
                  {comment.kind === 'remote' && comment.url && (
                    <a href={comment.url} target="_blank" rel="noreferrer noopener">original</a>
                  )}
                  {comment.canDelete && (confirmingId === comment.id ? (
                    <>
                      <button type="button" className="comment__danger" onClick={() => remove(comment.id)}>Remove</button>
                      <button type="button" onClick={() => setConfirmingId(null)}>Cancel</button>
                    </>
                  ) : (
                    <button type="button" onClick={() => setConfirmingId(comment.id)}>Delete</button>
                  ))}
                </div>
              </div>
            </li>
          ))}
        </ol>
      )}
      <FormMessage error={error} />
      {warningOpen && (
        <div className="comment-form__warning">
          <input
            id="comment-warning"
            className="input"
            type="text"
            aria-label="Content warning for your comment"
            placeholder="Content warning, shown instead of your comment"
            maxLength={MAX_CONTENT_WARNING_LENGTH}
            value={warning}
            onChange={e => setWarning(e.target.value)}
          />
          <EmojiButton inputId="comment-warning" value={warning} onChange={setWarning} maxLength={MAX_CONTENT_WARNING_LENGTH} />
        </div>
      )}
      <form className="comment-form" onSubmit={submit}>
        <Avatar username={user?.username} src={user?.iconUrl} size="sm" />
        <button
          type="button"
          className={`btn btn--sm comment-form__cw${warningOpen ? ' is-on' : ''}`}
          aria-pressed={warningOpen}
          title="Add a content warning"
          onClick={() => setWarningOpen(open => !open)}
        >
          CW
        </button>
        <input
          id={COMMENT_INPUT_ID}
          className="input"
          type="text"
          aria-label="Add a comment"
          placeholder="Add a comment…"
          maxLength={MAX_COMMENT_LENGTH}
          value={draft}
          onChange={e => setDraft(e.target.value)}
        />
        <EmojiButton inputId={COMMENT_INPUT_ID} value={draft} onChange={setDraft} maxLength={MAX_COMMENT_LENGTH} />
        <button className="btn btn--sm" type="submit" disabled={!draft.trim() || posting}>
          {posting ? 'Posting…' : 'Post'}
        </button>
      </form>
      <label className="comment-form__audience">
        <span>Visible to</span>
        <select
          className="input"
          value={audience}
          onChange={e => setAudience(e.target.value)}
        >
          <option value="">Same as the post</option>
          {audiencesFor(post).map(x => <option key={x.value} value={x.value}>{x.label}</option>)}
        </select>
        <span className="comment-form__audience-hint">
          {COMMENT_AUDIENCES.find(x => x.value === audience)?.hint || 'Whoever can see the post'}
        </span>
      </label>
    </div>
  );
}
