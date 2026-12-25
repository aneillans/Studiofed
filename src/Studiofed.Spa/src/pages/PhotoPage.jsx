import { useEffect, useRef, useState } from 'react';
import { Link, useLocation, useNavigate, useParams } from 'react-router-dom';
import { useAuth, getAuthBase, formatVisibility, isRestrictedVisibility, mediaUrlAt } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { isShown, postImages } from '../api/posts';
import { listLikers } from '../api/likes';
import { SensitiveCover, WarningLabel, WarningNotice } from '../components/SensitiveCover';
import { MediaImage } from '../components/MediaImage';
import { Avatar } from '../components/Avatar';
import { AccountCard } from '../components/AccountCard';
import { LikeButton } from '../components/LikeButton';
import { BoostButton } from '../components/BoostButton';
import { EmojiText } from '../components/EmojiText';
import { LinkedText } from '../components/LinkedText';
import { ShareButton } from '../components/ShareButton';
import { COMMENT_INPUT_ID, PostComments } from '../components/PostComments';
import { PostEditForm } from '../components/PostEditForm';
import { AddToAlbum } from '../components/AddToAlbum';
import { exifRows } from '../config/exifFormat';
import { getDecoratorClassBySeed } from '../config/photoPresentation';
import { useLike } from '../hooks/useLike';
import { useBoost } from '../hooks/useBoost';
import { usePlayback } from '../hooks/usePlayback';
import { AnimatedBadge } from '../components/AnimatedBadge';
import { useSensitive } from '../hooks/useSensitive';
import { imageAlt } from '../utils/postText';
import { useReloadOnRecovery } from '../hooks/useReloadOnRecovery';
import '../styles/profile-page.css';
import '../styles/photo-page.css';

const NO_NEIGHBOURS = { previousId: null, nextId: null };

function isTypingTarget(target) {
  return target instanceof HTMLElement
    && (target.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName));
}

// Shown width for srcset: the stage (viewport minus the 240px rail, padding and the 420px side panel; full width
// once the panel stacks below 900px), or less for tall images, which are capped at the viewport height.
// sizes can't read CSS variables, so the rail width is written out.
function photoSizes(image) {
  const narrow = '100vw';
  const wide = 'calc(100vw - 736px)';
  if (!(image.width > 0 && image.height > 0)) return `(max-width: 900px) ${narrow}, ${wide}`;
  const capped = `calc((100vh - 120px) * ${(image.width / image.height).toFixed(4)})`;
  return `(max-width: 900px) min(${narrow}, ${capped}), min(${wide}, ${capped})`;
}

// A post's page. With remote, a post kept from another server: read-only, with no stepping between posts.
export function PhotoPage({ remote = false }) {
  const { id } = useParams();
  const { token, user } = useAuth();
  const { name: siteName } = useBranding();
  const navigate = useNavigate();
  const location = useLocation();
  // Arriving from the next post with ←, start on this post's last image.
  const startAtLast = location.state?.at === 'last';
  const [imageIndex, setImageIndex] = useState(startAtLast ? Number.MAX_SAFE_INTEGER : 0);
  const touchStart = useRef(null);
  const [post, setPost] = useState(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [likersOpen, setLikersOpen] = useState(false);
  const [likers, setLikers] = useState({ id: null, items: [], error: '' });
  const [adjacent, setAdjacent] = useState({ id: null, ...NO_NEIGHBOURS });
  const [shownId, setShownId] = useState(id);
  const [editing, setEditing] = useState(false);
  const [confirmingDelete, setConfirmingDelete] = useState(false);
  const [albumsOpen, setAlbumsOpen] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [deleteError, setDeleteError] = useState('');
  const recovered = useReloadOnRecovery(Boolean(error));

  // Stepping to another image reuses this component, so reset the per-image state.
  if (shownId !== id) {
    setShownId(id);
    setImageIndex(startAtLast ? Number.MAX_SAFE_INTEGER : 0);
    setError('');
    setLikersOpen(false);
    setEditing(false);
    setConfirmingDelete(false);
    setDeleteError('');
  }

  // Only trust neighbours fetched for the image on screen, so quick presses never skip ahead.
  const neighbours = adjacent.id === id ? adjacent : NO_NEIGHBOURS;
  const isOwner = Boolean(!remote && user && post && post.id === id && user.username === post.username);
  const like = useLike(post, token);
  const boost = useBoost(post, token);
  const sensitivity = useSensitive(post);
  const mood = getDecoratorClassBySeed(id);
  const images = post && post.id === id ? postImages(post) : [];
  const index = Math.min(imageIndex, Math.max(0, images.length - 1));
  const image = images[index];
  // A server blocked here with "reject media" has its images left out: the post links to the original instead.
  const shown = Boolean(image) && !post?.mediaHidden && isShown(image);
  const several = images.length > 1;
  const playback = usePlayback(image?.animated, { hold: sensitivity.hideMedia, key: image?.id });

  function showImage(next) {
    setImageIndex(Math.max(0, Math.min(next, images.length - 1)));
  }

  useEffect(() => {
    let mounted = true;
    async function load() {
      setLoading(true);
      try {
        const base = getAuthBase();
        const res = await fetch(remote ? `${base}/remote-posts/${id}` : `${base}/images/${id}`, {
          headers: token ? { Authorization: `Bearer ${token}` } : {},
        });
        if (res.status === 401 && remote) throw new Error('Sign in to see posts from other servers.');
        if (!res.ok) throw new Error(`Not found (${res.status})`);
        const data = await res.json();
        if (mounted) {
          setPost(data);
          setError('');
        }
      } catch (err) {
        if (mounted) setError(err.message || 'Failed to load image');
      } finally {
        if (mounted) setLoading(false);
      }
    }
    if (id) load();
    return () => { mounted = false; };
  }, [id, token, remote, recovered]);

  useEffect(() => {
    if (!id || remote) return undefined;
    let mounted = true;
    fetch(`${getAuthBase()}/images/${id}/adjacent`, {
      headers: token ? { Authorization: `Bearer ${token}` } : {},
    })
      .then(res => (res.ok ? res.json() : NO_NEIGHBOURS))
      .then(data => {
        if (mounted) setAdjacent({ id, previousId: data.previousId ?? null, nextId: data.nextId ?? null });
      })
      .catch(() => {});
    return () => { mounted = false; };
  }, [id, token, remote, recovered]);

  // ← and → step through this post's images, then on to the neighbouring post.
  useEffect(() => {
    function onKeyDown(e) {
      if (e.defaultPrevented || e.altKey || e.ctrlKey || e.metaKey || e.shiftKey || isTypingTarget(e.target)) return;
      if (e.key === 'ArrowLeft') {
        if (index > 0) setImageIndex(index - 1);
        else if (neighbours.previousId) navigate(`/photo/${neighbours.previousId}`, { state: { at: 'last' } });
      }
      if (e.key === 'ArrowRight') {
        if (index < images.length - 1) setImageIndex(index + 1);
        else if (neighbours.nextId) navigate(`/photo/${neighbours.nextId}`);
      }
    }
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [navigate, neighbours.previousId, neighbours.nextId, index, images.length]);

  // The owner's list of who appreciated the post, loaded when opened and again when the count changes.
  useEffect(() => {
    if (!likersOpen || !isOwner || !token) return undefined;
    let mounted = true;
    listLikers(token, id)
      .then(items => { if (mounted) setLikers({ id, items, error: '' }); })
      .catch(err => { if (mounted) setLikers({ id, items: [], error: err.message || 'Could not load who appreciated this' }); });
    return () => { mounted = false; };
  }, [likersOpen, isOwner, token, id, like.count]);

  // Fetch the next image ahead of time so stepping to it is instant. Restricted images need the token, so skip them.
  const upcoming = images[index + 1];
  const restricted = post && !post.remote ? isRestrictedVisibility(post.visibility) : false;
  useEffect(() => {
    if (!upcoming || upcoming.kind !== 'image' || restricted) return;
    const preload = new Image();
    preload.referrerPolicy = 'no-referrer';
    preload.src = mediaUrlAt(upcoming.url, 1600);
  }, [upcoming, restricted]);

  async function deletePost() {
    setDeleting(true);
    setDeleteError('');
    try {
      const res = await fetch(`${getAuthBase()}/images/${post.id}`, {
        method: 'DELETE',
        headers: { Authorization: `Bearer ${token}` },
      });
      // 404: already gone, which is the outcome asked for.
      if (!res.ok && res.status !== 404) throw new Error(`Could not delete the image (${res.status})`);
      navigate('/profile', { replace: true });
    } catch (err) {
      setDeleteError(err.message || 'Could not delete the image');
      setDeleting(false);
    }
  }

  // The date shown, with the full date and time (in the reader's own locale and zone) on hover.
  const posted = post?.createdUtc ? new Date(post.createdUtc) : null;
  const postedDate = posted?.toLocaleDateString('en-US', { day: 'numeric', month: 'long', year: 'numeric' }) ?? '';
  const postedDetail = posted?.toLocaleString(undefined, {
    weekday: 'long', day: 'numeric', month: 'long', year: 'numeric', hour: '2-digit', minute: '2-digit', timeZoneName: 'short',
  }) ?? '';

  return (
    <main>
      <Link className="photo-back" to="/feed">
        <svg aria-hidden="true"><use href="#i-back" /></svg>
        Back to feed
      </Link>

      {loading && !post && (
        <div style={{ padding: '40px', textAlign: 'center', color: 'var(--muted)' }}>Loading…</div>
      )}
      {error && (
        <div className="auth-error" style={{ margin: '24px' }}>{error}</div>
      )}

      {post && !error && (
        <div className="photo-view" data-card>
          {/* Left — image */}
          <div className="photo-stage">
            <div
              className={`photo photo--full ${mood}`}
              style={{ aspectRatio: image?.width && image?.height ? `${image.width} / ${image.height}` : '3 / 2' }}
              {...playback.hover}
              onTouchStart={e => { touchStart.current = e.touches[0].clientX; }}
              onTouchEnd={e => {
                if (touchStart.current === null || !several) return;
                const dx = e.changedTouches[0].clientX - touchStart.current;
                touchStart.current = null;
                if (Math.abs(dx) > 40) showImage(index + (dx < 0 ? 1 : -1));
              }}
            >
              {shown && (
                <SensitiveCover post={post} state={sensitivity} blurHash={image.blurHash}>
                  <MediaImage
                    key={image.id}
                    url={image.url}
                    blurHash={image.blurHash}
                    alt={imageAlt(post, sensitivity, image.altText)}
                    title={sensitivity.hideMedia ? undefined : image.altText || undefined}
                    restricted={restricted}
                    token={token}
                    sizes={photoSizes(image)}
                    width={2400}
                    playing={playback.playing}
                    video={image.kind === 'gif'}
                  />
                </SensitiveCover>
              )}
              {shown && image.animated && !sensitivity.hideMedia && (
                <AnimatedBadge playing={playback.playing} onToggle={playback.toggle} />
              )}
              {image && !shown && (
                <a className="photo-external" href={post.url || image.url} target="_blank" rel="noreferrer noopener">
                  <svg aria-hidden="true"><use href="#i-globe" /></svg>
                  {post.mediaHidden ? (
                    <>
                      <strong>Media hidden</strong>
                      <span>{siteName} hides images from {post.domain}. Open it there.</span>
                    </>
                  ) : (
                    <>
                      <strong>{image.kind === 'video' ? 'Video' : image.kind === 'audio' ? 'Audio' : 'Attachment'}</strong>
                      <span>{siteName} shows photos only. Open it on {post.domain}.</span>
                    </>
                  )}
                </a>
              )}
              {neighbours.previousId && (
                <Link
                  className="icon-btn photo-nav photo-nav--prev"
                  to={`/photo/${neighbours.previousId}`}
                  aria-label="Previous post"
                  title="Previous post"
                >
                  <svg aria-hidden="true"><use href="#i-back" /></svg>
                </Link>
              )}
              {neighbours.nextId && (
                <Link
                  className="icon-btn photo-nav photo-nav--next"
                  to={`/photo/${neighbours.nextId}`}
                  aria-label="Next post"
                  title="Next post"
                >
                  <svg aria-hidden="true"><use href="#i-chevron" /></svg>
                </Link>
              )}
              {several && (
                <span className="photo-count" aria-hidden="true">{index + 1} / {images.length}</span>
              )}
            </div>
            {several && (
              <div className="carousel" role="group" aria-label={`Image ${index + 1} of ${images.length} in this post`}>
                <button className="icon-btn" type="button" aria-label="Previous image in this post" disabled={index === 0} onClick={() => showImage(index - 1)}>
                  <svg aria-hidden="true"><use href="#i-back" /></svg>
                </button>
                <div className="carousel__dots">
                  {images.map((item, i) => (
                    <button
                      key={item.id}
                      type="button"
                      className={`carousel__dot${i === index ? ' is-on' : ''}`}
                      aria-label={`Show image ${i + 1}`}
                      aria-current={i === index ? 'true' : undefined}
                      onClick={() => showImage(i)}
                    />
                  ))}
                </div>
                <button className="icon-btn" type="button" aria-label="Next image in this post" disabled={index === images.length - 1} onClick={() => showImage(index + 1)}>
                  <svg aria-hidden="true"><use href="#i-chevron" /></svg>
                </button>
              </div>
            )}
          </div>

          {/* Right — meta */}
          <div className="photo-meta stack stack--md">
            <h1 className="sr-only">Post by {post.displayName || post.username}</h1>
            {/* Author */}
            <div className="spread">
              <Link className="row author-link" to={`/@${post.username}`}>
                <Avatar username={post.username} src={post.avatarUrl} />
                <span className="stack">
                  <strong><EmojiText text={post.displayName || post.username} emojis={post.emojis} /></strong>
                  <span className="muted" style={{ fontFamily: 'var(--font-mono)', fontSize: '12px' }}>
                    @{post.username}
                  </span>
                </span>
              </Link>
              {isOwner && !editing && (
                <div className="row" style={{ gap: '6px' }}>
                  <button
                    className="btn btn--sm"
                    type="button"
                    onClick={() => {
                      setEditing(true);
                      setConfirmingDelete(false);
                    }}
                  >
                    Edit
                  </button>
                  <button className="btn btn--sm" type="button" aria-expanded={albumsOpen} onClick={() => setAlbumsOpen(open => !open)}>
                    Albums
                  </button>
                  <button className="btn btn--sm btn--danger" type="button" onClick={() => setConfirmingDelete(true)}>
                    Delete
                  </button>
                </div>
              )}
            </div>

            {isOwner && albumsOpen && !editing && <AddToAlbum post={post} token={token} onClose={() => setAlbumsOpen(false)} />}

            {confirmingDelete && (
              <div className="photo-confirm stack stack--sm" role="alertdialog" aria-labelledby="delete-title" aria-describedby="delete-detail">
                <strong id="delete-title">{several ? `Delete this post and its ${images.length} images?` : 'Delete this image?'}</strong>
                <p id="delete-detail" className="muted">
                  It is removed from {siteName}, and servers it was shared with are told to remove it. This can&apos;t be undone.
                </p>
                {deleteError && <div className="auth-error" role="alert">{deleteError}</div>}
                <div className="row">
                  <button className="btn btn--sm btn--danger" type="button" onClick={deletePost} disabled={deleting}>
                    {deleting ? 'Deleting…' : 'Delete image'}
                  </button>
                  <button className="btn btn--sm" type="button" onClick={() => setConfirmingDelete(false)} disabled={deleting}>
                    Cancel
                  </button>
                </div>
              </div>
            )}

            {editing ? (
              <PostEditForm
                post={post}
                token={token}
                onSaved={updated => {
                  setPost(updated);
                  setEditing(false);
                }}
                onCancel={() => setEditing(false)}
              />
            ) : (
              <>
                {/* A content warning stands in for the caption and alt text until opened. */}
                {sensitivity.hideText && (
                  <WarningNotice warning={sensitivity.warning} emojis={post.emojis} onReveal={sensitivity.reveal} />
                )}

                {/* The caption, with its line breaks. The alt text belongs to the image (alt and hover title). */}
                {post.caption && !sensitivity.hideText && (
                  <div className="stack stack--sm">
                    <WarningLabel warning={sensitivity.warning} emojis={post.emojis} />
                    <p className="photo-caption"><LinkedText text={post.caption} remote={Boolean(post.remote)} emojis={post.emojis} mentions={post.mentions} /></p>
                  </div>
                )}

                {posted && (
                  <time className="photo-subline muted" dateTime={post.createdUtc} title={postedDetail}>
                    {postedDate}
                  </time>
                )}

                {post.remote && post.url && (
                  <a className="photo-origin" href={post.url} target="_blank" rel="noreferrer noopener">
                    <svg aria-hidden="true"><use href="#i-globe" /></svg>
                    View the original on {post.domain}
                  </a>
                )}

                {post.tags?.length > 0 && (
                  <div className="row photo-tags">
                    {post.tags.map(tag => (
                      <Link key={tag} className="chip chip--tag" to={`/explore?tag=${encodeURIComponent(tag)}`}>
                        {tag}
                      </Link>
                    ))}
                  </div>
                )}
              </>
            )}

            {/* Actions */}
            <div className="stack stack--sm">
              <div className="spread">
                <div className="row" style={{ gap: '2px' }}>
                  {user && <LikeButton like={like} />}
                  {user && post && <BoostButton post={post} boost={boost} />}
                  {user && (
                    <button className="icon-btn" type="button" aria-label="Comment" onClick={() => document.getElementById(COMMENT_INPUT_ID)?.focus()}>
                      <svg aria-hidden="true"><use href="#i-comment" /></svg>
                    </button>
                  )}
                </div>
                <div className="row" style={{ gap: '2px' }}>
                  <ShareButton post={post} />
                </div>
              </div>
              {like.count > 0 && (
                <div className="photo-likes">
                  {isOwner ? (
                    <button
                      className="photo-likes__toggle"
                      type="button"
                      aria-expanded={likersOpen}
                      aria-controls="photo-likers"
                      onClick={() => setLikersOpen(open => !open)}
                    >
                      <strong>{like.count.toLocaleString()}</strong> {like.count === 1 ? 'appreciation' : 'appreciations'}
                      <svg aria-hidden="true"><use href="#i-chevron" /></svg>
                    </button>
                  ) : (
                    <span><strong>{like.count.toLocaleString()}</strong> {like.count === 1 ? 'appreciation' : 'appreciations'}</span>
                  )}
                </div>
              )}
              {isOwner && likersOpen && like.count > 0 && (
                <div id="photo-likers" className="photo-likers stack stack--sm">
                  <span className="eyebrow">APPRECIATED BY</span>
                  {likers.error && <div className="auth-error" role="alert">{likers.error}</div>}
                  {!likers.error && likers.id !== id && <span className="muted">Loading…</span>}
                  {likers.id === id && likers.items.map(account => (
                    <AccountCard key={`${account.kind}:${account.handle}`} account={account} compact />
                  ))}
                </div>
              )}
            </div>

            <hr className="divider" />

            {/* EXIF */}
            {post && (
              <div className="stack stack--sm">
                <span className="eyebrow">IMAGE INFO{several ? ` · ${index + 1} OF ${images.length}` : ''}</span>
                <dl className="exif">
                  {exifRows(image?.exif).map(([label, value]) => (
                    <div key={label} className="exif__row">
                      <dt className="exif__label">{label}</dt>
                      <dd className="exif__value">{value}</dd>
                    </div>
                  ))}
                  {image?.width && image?.height && (
                    <div className="exif__row">
                      <dt className="exif__label">Dimensions</dt>
                      <dd className="exif__value">{image.width} × {image.height}</dd>
                    </div>
                  )}
                  {post.license && (
                    <div className="exif__row">
                      <dt className="exif__label">Licence</dt>
                      <dd className="exif__value">
                        {post.license.url
                          ? <a href={post.license.url} target="_blank" rel="noopener noreferrer license">{post.license.name}</a>
                          : post.license.name}
                      </dd>
                    </div>
                  )}
                  <div className="exif__row">
                    <dt className="exif__label">Visibility</dt>
                    <dd className="exif__value">{formatVisibility(post.visibility)}</dd>
                  </div>
                  {post.remote && (
                    <div className="exif__row">
                      <dt className="exif__label">Server</dt>
                      <dd className="exif__value">{post.domain}</dd>
                    </div>
                  )}
                </dl>
              </div>
            )}

            {/* Comments: only for signed-in people. */}
            {user && post.id === id && (
              <>
                <hr className="divider" />
                <PostComments post={post} token={token} user={user} />
              </>
            )}
          </div>
        </div>
      )}

      <style>{`
        .photo-view {
          display: grid;
          grid-template-columns: minmax(0, 1fr) 420px;
          gap: 28px;
          align-items: start;
          padding: 24px;
        }
        .photo-back {
          display: inline-flex;
          align-items: center;
          gap: 8px;
          margin: 20px 24px 0;
          color: var(--muted);
          font-weight: 550;
        }
        .photo-back:hover { color: var(--fg); }
        .photo-back svg { width: 18px; height: 18px; }
        .photo-stage {
          position: sticky;
          top: 24px;
        }
        .photo-nav {
          position: absolute;
          top: 50%;
          transform: translateY(-50%);
          z-index: 5;
          background: rgba(0,0,0,0.5);
          color: var(--fg);
          backdrop-filter: blur(6px);
          -webkit-backdrop-filter: blur(6px);
        }
        .photo-nav:hover { background: rgba(0,0,0,0.72); color: var(--fg); }
        .photo--full { max-height: calc(100vh - 120px); touch-action: pan-y; }
        .photo-external {
          position: absolute;
          inset: 0;
          display: flex;
          flex-direction: column;
          align-items: center;
          justify-content: center;
          gap: 8px;
          padding: 24px;
          color: var(--fg);
          text-align: center;
        }
        .photo-external svg { width: 32px; height: 32px; color: var(--muted); }
        .photo-external span { color: var(--muted); font-size: 13px; }
        .photo-origin {
          display: inline-flex;
          align-items: center;
          gap: 8px;
          color: var(--muted);
          font-size: 13px;
        }
        .photo-origin:hover { color: var(--fg); }
        .photo-origin svg { width: 16px; height: 16px; }
        .photo-count {
          position: absolute;
          top: 12px;
          right: 12px;
          z-index: 5;
          padding: 2px 10px;
          border-radius: 999px;
          background: rgba(0,0,0,0.6);
          color: var(--fg);
          font-family: var(--font-mono);
          font-size: 12px;
        }
        .carousel {
          display: flex;
          align-items: center;
          justify-content: center;
          gap: 10px;
          margin-top: 10px;
        }
        .carousel .icon-btn:disabled { opacity: 0.3; }
        .carousel__dots { display: flex; flex-wrap: wrap; justify-content: center; gap: 8px; }
        .carousel__dot {
          width: 8px;
          height: 8px;
          padding: 0;
          border: 0;
          border-radius: 50%;
          background: var(--border-strong);
          cursor: pointer;
        }
        .carousel__dot.is-on { background: var(--accent); transform: scale(1.25); }
        .photo-confirm {
          padding: 14px 16px;
          border: 1px solid color-mix(in oklch, var(--danger) 35%, transparent);
          border-radius: var(--radius);
          background: color-mix(in oklch, var(--danger) 8%, transparent);
        }
        .photo-confirm p { font-size: 13px; }
        .photo--full img { object-fit: contain; }
        .photo-nav--prev { left: 12px; }
        .photo-nav--next { right: 12px; }
        .photo-meta { min-width: 0; }
        .photo-likes {
          font-family: var(--font-mono);
          font-size: 13px;
          font-variant-numeric: tabular-nums;
          color: var(--muted);
        }
        .photo-likes strong { color: var(--fg); }
        @media (max-width: 900px) {
          .photo-view { grid-template-columns: 1fr; gap: 20px; }
          .photo-stage { position: static; top: auto; }
        }
        @media (max-width: 699px) {
          .photo-view { padding: 16px; }
          .photo-back { margin: 16px 16px 0; }
        }
      `}</style>
    </main>
  );
}

