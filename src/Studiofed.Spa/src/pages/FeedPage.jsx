import { useEffect, useRef, useState } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { matchesSearch, searchTarget } from '../utils/search';
import { useAuth } from '../contexts/AuthContext';
import { isRestrictedVisibility } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { request } from '../api/request';
import { getDecoratorClassByIndex } from '../config/photoPresentation';
import { Avatar } from '../components/Avatar';
import { MediaImage } from '../components/MediaImage';
import { HiddenMedia } from '../components/HiddenMedia';
import { ImageCount } from '../components/ImageCount';
import { CoverButton, SensitiveCover, WarningLabel, WarningNotice } from '../components/SensitiveCover';
import { LikeButton } from '../components/LikeButton';
import { BoostButton } from '../components/BoostButton';
import { EmojiText } from '../components/EmojiText';
import { LinkedText } from '../components/LinkedText';
import { ShareButton } from '../components/ShareButton';
import { LoadError } from '../components/LoadError';
import { LoadMore } from '../components/LoadMore';
import { usePagedPosts } from '../hooks/usePagedPosts';
import { postPath } from '../api/posts';
import { useLike } from '../hooks/useLike';
import { useBoost } from '../hooks/useBoost';
import { usePlayback } from '../hooks/usePlayback';
import { AnimatedBadge } from '../components/AnimatedBadge';
import { useSensitive } from '../hooks/useSensitive';
import { imageAlt } from '../utils/postText';
import { isComposing } from '../utils/keyboard';
import { useDocumentTitle } from '../hooks/useDocumentTitle';
import { FormMessage } from '../components/FormMessage';
import '../styles/feed-page.css';

function moodForIndex(i) {
  return getDecoratorClassByIndex(i);
}

function FeedCard({ post, index, token }) {
  const like = useLike(post, token);
  const boost = useBoost(post, token);
  const sensitivity = useSensitive(post);
  const opener = useRef(null);
  const { playing, hover } = usePlayback(post.animated, { hold: sensitivity.hideMedia });

  const postedAgo = post.createdUtc
    ? (() => {
        const diff = Date.now() - new Date(post.createdUtc).getTime();
        const h = Math.floor(diff / 3600000);
        if (h < 1) return 'just now';
        if (h < 24) return `${h}h`;
        return `${Math.floor(h / 24)}d`;
      })()
    : '';

  return (
    <article className="feed-card reveal hover-lift" data-card>
      {/* In the feed because you, or an account you follow, boosted it. */}
      {post.boostedBy && (
        <p className="feed-card__boost">
          <svg width="16" height="16" aria-hidden="true"><use href="#i-boost" /></svg>
          <Link className="author-link" to={`/@${post.boostedBy.handle}`} title={`@${post.boostedBy.handle}`}><EmojiText text={post.boostedBy.displayName} emojis={post.boostedBy.emojis} /></Link>
          <span>boosted</span>
        </p>
      )}
      <div className="feed-card__head">
        <Link to={`/@${post.username}`} aria-hidden="true" tabIndex={-1}>
          <Avatar username={post.username} src={post.avatarUrl} />
        </Link>
        <div>
          <Link className="feed-card__name author-link" to={`/@${post.username}`}><EmojiText text={post.displayName || post.username} emojis={post.emojis} /></Link>
          <span className="feed-card__sub">@{post.username} · {postedAgo}</span>
        </div>
      </div>

      <div className={`photo ${moodForIndex(index)}`} style={{ aspectRatio: '4 / 5' }} {...hover}>
        <Link ref={opener} className="feed-card__open" to={postPath(post)} aria-label={`Open image by @${post.username}${post.mediaCount > 1 ? `, ${post.mediaCount} images` : ''}`}>
          {post.mediaHidden ? <HiddenMedia post={post} /> : (
          <SensitiveCover post={post} state={sensitivity} interactive={false} label={false}>
            <MediaImage
              url={post.mediaUrl}
              blurHash={post.blurHash}
              alt={imageAlt(post, sensitivity)}
              restricted={!post.remote && isRestrictedVisibility(post.visibility)}
              token={token}
              sizes="(max-width: 640px) 100vw, 600px"
              loading="lazy"
              playing={playing}
              video={post.mediaKind === 'gif'}
            />
          </SensitiveCover>
          )}
          {post.mediaCount > 1 && <ImageCount count={post.mediaCount} />}
          {post.animated && <AnimatedBadge />}
        </Link>
        {/* Beside the link, not in it. Opening it moves focus to the link, as the button goes. */}
        {sensitivity.hideMedia && !post.mediaHidden && (
          <CoverButton warning={sensitivity.warning} emojis={post.emojis} onReveal={() => { sensitivity.reveal(); opener.current.focus(); }} />
        )}
      </div>

      <div className="feed-card__actions">
        {token && <LikeButton like={like} size="22" />}
        {token && <BoostButton post={post} boost={boost} size="22" />}
        {token && (
          <Link className="icon-btn" to={postPath(post)} aria-label="Comments">
            <svg width="22" height="22" aria-hidden="true"><use href="#i-comment" /></svg>
          </Link>
        )}
        <ShareButton post={post} className="icon-btn feed-card__share" size={22} />
      </div>

      {like.count > 0 && (
        <div className="feed-card__likes">
          <span><strong>{like.count.toLocaleString()}</strong> {like.count === 1 ? 'appreciation' : 'appreciations'}</span>
        </div>
      )}

      {sensitivity.hideText ? (
        <WarningNotice className="feed-card__warning" warning={sensitivity.warning} emojis={post.emojis} onReveal={sensitivity.reveal} />
      ) : post.caption && (
        <p className="feed-card__caption">
          <span className="name">@{post.username}</span>
          <WarningLabel warning={sensitivity.warning} emojis={post.emojis} />
          <LinkedText text={post.caption} remote={Boolean(post.remote)} emojis={post.emojis} mentions={post.mentions} />
        </p>
      )}

      <div className="feed-card__comments">
        <Link to={postPath(post)}>View image</Link>
        {post.remote && post.url && (
          <a className="feed-card__origin" href={post.url} target="_blank" rel="noreferrer noopener">
            via {post.domain}
          </a>
        )}
      </div>
    </article>
  );
}

export function FeedPage() {
  useDocumentTitle('Feed');
  const { user, token } = useAuth();
  const { name: siteName } = useBranding();
  const [search, setSearch] = useState('');
  // Signed in: your posts and those of people you follow. Signed out: everyone's public posts.
  const paged = usePagedPosts(token ? '/feed' : '/images', { token, pageSize: 12 });
  const { items: images, loading, error } = paged;

  const [trending, setTrending] = useState([]);
  useEffect(() => {
    let mounted = true;
    request('/tags/trending?limit=10')
      .then(data => { if (mounted) setTrending(data); })
      .catch(() => {});
    return () => { mounted = false; };
  }, []);

  const filtered = images.filter(img => matchesSearch(img, search, { expandWarnings: Boolean(user?.expandContentWarnings) }));
  const navigate = useNavigate();
  function onSearchKey(e) {
    const target = e.key === 'Enter' && !isComposing(e) ? searchTarget(search) : null;
    if (target) {
      setSearch('');
      navigate(target);
    }
  }

  return (
    <main>
      {/* Topbar */}
      <div className="topbar">
        <h1 className="sr-only">Feed</h1>
        <div className="search">
          <svg aria-hidden="true"><use href="#i-search" /></svg>
          <input
            type="search"
            data-search
            placeholder="Filter loaded photos, or open a #tag or @person"
            aria-label="Filter loaded photos, or open a #tag or @person"
            value={search}
            onChange={e => setSearch(e.target.value)}
            onKeyDown={onSearchKey}
          />
        </div>
        <div className="topbar__actions">
          {!token && <Link className="btn btn--primary btn--sm" to="/auth">Sign in</Link>}
        </div>
      </div>

      {/* Feed layout */}
      <div className="feed-layout">
        {/* Feed column */}
        <div className="feed-main">
          {loading && (
            <div style={{ padding: '40px', textAlign: 'center', color: 'var(--muted)' }}>
              Loading feed…
            </div>
          )}
          {error && images.length === 0 && <LoadError error={error} onRetry={paged.reload}>The feed couldn’t be loaded.</LoadError>}
          <FormMessage error={images.length > 0 && error?.message} boxStyle={{ margin: '16px 0' }} />
          {!loading && filtered.length === 0 && !error && (
            <div style={{ padding: '40px', textAlign: 'center', color: 'var(--muted)' }}>
              {search.trim() && images.length > 0 ? 'No matches in the photos loaded so far.' : token ? (
                <>
                  Your feed shows your work and the people you follow.{' '}
                  <Link to="/explore" style={{ color: 'var(--accent)' }}>Find people on Explore</Link>
                  {' '}or{' '}
                  <Link to="/profile?tab=following" style={{ color: 'var(--accent)' }}>follow someone by handle</Link>.
                </>
              ) : (
                <>
                  No images yet.{' '}
                  <Link to="/upload" style={{ color: 'var(--accent)' }}>Publish the first one.</Link>
                </>
              )}
            </div>
          )}
          {filtered.map((post, i) => (
            <FeedCard key={post.id} post={post} index={i} token={token} />
          ))}
          {!loading && <LoadMore paged={paged} paused={Boolean(search.trim())} />}
        </div>

        {/* Sidebar */}
        <aside className="feed-side" aria-label="Discover">
          {user && (
            <div className="feed-side__block">
              <div className="feed-post">
                <Avatar username={user.username} src={user.iconUrl} size="sm" />
                <Link className="feed-post__field" to="/upload">
                  Post a new image…
                  <svg width="18" height="18" aria-hidden="true"><use href="#i-image" /></svg>
                </Link>
              </div>
            </div>
          )}

          <div className="feed-side__block">
            <h2 className="feed-side__title">Trending tags</h2>
            {trending.length > 0 ? (
              <div className="feed-tags">
                {trending.map(({ tag, count }) => (
                  <Link
                    key={tag}
                    className="chip chip--tag"
                    to={`/explore?tag=${encodeURIComponent(tag)}`}
                    title={`${count} ${count === 1 ? 'image' : 'images'} in the last 30 days`}
                  >
                    {tag}{' '}
                    <span className="feed-tags__count">{count}<span className="sr-only"> {count === 1 ? 'image' : 'images'}</span></span>
                  </Link>
                ))}
              </div>
            ) : (
              <p className="muted feed-tags__empty">No tags in the last 30 days.</p>
            )}
          </div>

          <p className="feed-foot">{siteName} — Made for the image</p>
        </aside>
      </div>

      <style>{`
        .feed-layout {
          display: grid;
          grid-template-columns: minmax(0, 600px) 300px;
          gap: 32px;
          justify-content: center;
          align-items: start;
          padding: 24px;
        }
        .feed-main { min-width: 0; }
        .feed-side {
          position: sticky;
          top: 88px;
          display: flex;
          flex-direction: column;
          gap: 20px;
        }
        .feed-side__block {
          background: var(--surface);
          border: 1px solid var(--border);
          border-radius: var(--radius);
          padding: 16px;
        }
        .feed-side__title {
          font-size: 12px;
          font-weight: 550;
          letter-spacing: 0.08em;
          text-transform: uppercase;
          color: var(--muted);
          margin-bottom: 14px;
        }
        .feed-post {
          display: flex;
          align-items: center;
          gap: 10px;
        }
        .feed-post__field {
          flex: 1;
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 10px;
          height: 40px;
          padding: 0 14px;
          border-radius: 999px;
          background: var(--surface-2);
          border: 1px solid var(--border);
          color: var(--faint);
          font-size: 14px;
          transition: border-color 0.18s var(--ease), color 0.18s var(--ease);
        }
        .feed-post__field:hover {
          border-color: var(--border-strong);
          color: var(--muted);
        }
        .feed-post__field svg { width: 18px; height: 18px; flex: none; }
        .feed-tags { display: flex; flex-wrap: wrap; gap: 8px; }
        .feed-tags__count { margin-left: 6px; color: var(--faint); }
        .feed-tags__empty { font-size: 13px; margin: 0; }
        .feed-foot {
          font-size: 12px;
          color: var(--faint);
          padding: 0 4px;
        }
        @media (max-width: 1023px) {
          .feed-layout { grid-template-columns: minmax(0, 600px); }
          .feed-side { display: none; }
        }
      `}</style>
    </main>
  );
}


