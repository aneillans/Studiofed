import { getAuthBase } from '../contexts/AuthContext';

// Used until the server's own limits arrive, and if they can't be fetched. Match PostOptions' defaults.
export const DEFAULT_POST_LIMITS = { maxImagesPerPost: 10, maxFileBytes: 20_000_000 };

let limitsRequest = null;

// The server's limits on a new post: how many images and how large each may be. Fetched once per page load.
export function fetchPostLimits() {
  limitsRequest ??= fetch(`${getAuthBase()}/images/limits`)
    .then(res => (res.ok ? res.json() : DEFAULT_POST_LIMITS))
    .then(data => ({
      maxImagesPerPost: data.maxImagesPerPost || DEFAULT_POST_LIMITS.maxImagesPerPost,
      maxFileBytes: data.maxFileBytes || DEFAULT_POST_LIMITS.maxFileBytes,
    }))
    .catch(() => {
      limitsRequest = null;
      return DEFAULT_POST_LIMITS;
    });
  return limitsRequest;
}

// Where a post opens: its photo page here, or the page for a post kept from another server.
export function postPath(post) {
  return post.remote ? `/remote/${post.id}` : `/photo/${post.id}`;
}

// Remote images are linked from the author's server, so they're loaded without sending this page's address.
export function isExternalUrl(url) {
  return typeof url === 'string' && /^https?:\/\//i.test(url);
}

// Whether Studiofed shows this item itself: an image, or a GIF another server sent as an MP4 (kind 'gif').
export function isShown(item) {
  return item?.kind === 'image' || item?.kind === 'gif';
}

// A post's media in order, each with a kind: image, gif, video, audio or other (only remote posts have the last four).
// Posts from before multi-image support, or without a media list, have just the cover.
export function postImages(post) {
  if (post?.media?.length) return post.media.map(m => ({ kind: 'image', ...m }));
  if (!post?.mediaUrl) return [];
  return [{
    id: post.id,
    url: post.mediaUrl,
    width: post.width,
    height: post.height,
    blurHash: post.blurHash,
    altText: post.altText,
    exif: post.exif,
    animated: Boolean(post.animated),
    kind: 'image',
  }];
}
