import { Link } from 'react-router-dom';
import { formatVisibility, isRestrictedVisibility } from '../contexts/AuthContext';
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

function hasDimensions(post) {
  return post.width > 0 && post.height > 0;
}

// Posts without stored dimensions are placed as squares, then take their natural height once loaded.
function aspectRatioOf(post) {
  return hasDimensions(post) ? post.width / post.height : 1;
}

function GalleryTile({ post, index, columnWidth, token, showAuthor, showVisibility }) {
  const { playing, hover } = usePlayback(post.animated, { hold: useSensitive(post).hideMedia });
  // Hidden media has no image to take its height from, so it keeps the square Masonry placed it as.
  const sized = hasDimensions(post) || post.mediaHidden;
  return (
    <Link
      to={postPath(post)}
      className="gallery-tile"
      aria-label={post.caption || `Image ${index + 1}`}
      {...hover}
    >
      <div
        className={`photo ${sized ? '' : 'photo--natural'} ${getDecoratorClassByIndex(index)}`}
        style={sized ? { aspectRatio: aspectRatioOf(post) } : undefined}
      >
        {post.mediaHidden ? <HiddenMedia post={post} /> : (
        <SensitiveCover post={post} interactive={false}>
          <MediaImage
            url={post.mediaUrl}
            blurHash={post.blurHash}
            alt={post.altText || post.caption || 'Image'}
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
        {!post.boostedBy && showVisibility && post.visibility && post.visibility !== 'Public' && (
          <span className="gallery-badge">{formatVisibility(post.visibility)}</span>
        )}
        {showAuthor && (
          <div className="photo__meta">
            {post.caption && <strong>{post.caption.slice(0, 40)}{post.caption.length > 40 ? '…' : ''}</strong>}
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
