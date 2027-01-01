import { Link } from 'react-router-dom';
import { formatVisibility, isRestrictedVisibility } from '../contexts/AuthContext';
import { visibilityLabel } from '../config/postOptions';
import { getDecoratorClassByIndex } from '../config/photoPresentation';
import { MediaImage } from './MediaImage';
import { HiddenMedia } from './HiddenMedia';
import { Masonry } from './Masonry';
import { ImageCount } from './ImageCount';
import { SensitiveCover } from './SensitiveCover';
import { postPath } from '../api/posts';
import { AnimatedBadge } from './AnimatedBadge';
import { usePlayback } from '../hooks/usePlayback';
import { useSensitive } from '../hooks/useSensitive';
import { imageAlt, postLabel } from '../utils/postText';

function hasDimensions(post) {
  return post.width > 0 && post.height > 0;
}

// Posts without stored dimensions are placed as squares, then take their natural height once loaded.
function aspectRatioOf(post) {
  return hasDimensions(post) ? post.width / post.height : 1;
}

function GalleryTile({ post, index, columnWidth, token, showAuthor, showVisibility }) {
  const sensitivity = useSensitive(post);
  const { playing, hover } = usePlayback(post.animated, { hold: sensitivity.hideMedia });
  const text = sensitivity.hideText ? `CW · ${sensitivity.warning}` : post.caption;
  // Hidden media has no image to take its height from, so it keeps the square Masonry placed it as.
  const sized = hasDimensions(post) || post.mediaHidden;
  const visibility = !post.boostedBy && showVisibility && post.visibility && post.visibility !== 'Public' ? visibilityLabel(formatVisibility(post.visibility)) : '';
  // Replaces what's in the link for a screen reader, so it has what the badges say.
  const label = [
    postLabel(post, sensitivity),
    post.mediaCount > 1 && `${post.mediaCount} images`,
    post.boostedBy && `boosted, by @${post.username}`,
    visibility,
  ].filter(Boolean).join(', ');
  return (
    <Link
      to={postPath(post)}
      className="gallery-tile"
      aria-label={label}
      {...hover}
    >
      <div
        className={`photo ${sized ? '' : 'photo--natural'} ${getDecoratorClassByIndex(index)}`}
        style={sized ? { aspectRatio: aspectRatioOf(post) } : undefined}
      >
        {post.mediaHidden ? <HiddenMedia post={post} /> : (
        <SensitiveCover post={post} state={sensitivity} interactive={false}>
          <MediaImage
            url={post.mediaUrl}
            blurHash={post.blurHash}
            alt={imageAlt(post, sensitivity)}
            restricted={!post.remote && isRestrictedVisibility(post.visibility)}
            token={token}
            loading="lazy"
            sizes={`${Math.ceil(columnWidth)}px`}
            width={columnWidth > 480 ? 960 : 480}
            playing={playing}
            video={post.mediaKind === 'gif'}
          />
        </SensitiveCover>
        )}
        {post.mediaCount > 1 && <ImageCount count={post.mediaCount} />}
        {post.animated && <AnimatedBadge />}
        {post.boostedBy && (
          <span className="gallery-badge" title={`Boosted by @${post.boostedBy.handle}, by @${post.username}`}>
            <svg width="12" height="12" aria-hidden="true"><use href="#i-boost" /></svg> @{post.username}
          </span>
        )}
        {visibility && <span className="gallery-badge">{visibility}</span>}
        {showAuthor && (
          <div className="photo__meta">
            {text && <strong>{text.slice(0, 40)}{text.length > 40 ? '…' : ''}</strong>}
            <span className="muted">@{post.username}</span>
          </div>
        )}
      </div>
    </Link>
  );
}

// A masonry wall of posts at their own proportions, each loading the rendition that fits its column.
export function GalleryWall({ posts, token = '', showAuthor = false, showVisibility = false }) {
  return (
    <Masonry
      items={posts}
      getAspectRatio={aspectRatioOf}
      renderItem={(post, index, columnWidth) => (
        <GalleryTile
          key={post.id}
          post={post}
          index={index}
          columnWidth={columnWidth}
          token={token}
          showAuthor={showAuthor}
          showVisibility={showVisibility}
        />
      )}
    />
  );
}
