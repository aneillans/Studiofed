// What a post's text may say while useSensitive holds something back. `state` is what that hook returned.

// The name of a link to the post, which a screen reader reads out: never a caption still behind its warning.
export function postLabel(post, state) {
  if (state.hideText) return `Content warning: ${state.warning}`;
  if (state.hideMedia) return `Sensitive image by @${post.username}`;
  return post.caption || `Image by @${post.username}`;
}

const MAX_TITLE = 60;

// The title of a post's page. Titles stay in history and show on a shared screen, so with a content warning it's the
// warning, even once the caption has been opened.
export function postTitle(post) {
  const text = (post.contentWarning ? `CW: ${post.contentWarning}` : post.caption || '').replace(/\s+/g, ' ').trim();
  if (!text) return `Photo by @${post.username}`;
  const letters = Array.from(text);
  return letters.length > MAX_TITLE ? `${letters.slice(0, MAX_TITLE - 1).join('').trimEnd()}…` : text;
}

// An image's alt text. Empty while the image is covered, as it says what the cover is there to hide.
export function imageAlt(post, state, altText = post.altText) {
  return state.hideMedia ? '' : altText || post.caption || 'Image';
}
