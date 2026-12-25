// What a post's text may say while useSensitive holds something back. `state` is what that hook returned.

// The name of a link to the post, which a screen reader reads out: never a caption still behind its warning.
export function postLabel(post, state) {
  if (state.hideText) return `Content warning: ${state.warning}`;
  if (state.hideMedia) return `Sensitive image by @${post.username}`;
  return post.caption || `Image by @${post.username}`;
}

// An image's alt text. Empty while the image is covered, as it says what the cover is there to hide.
export function imageAlt(post, state, altText = post.altText) {
  return state.hideMedia ? '' : altText || post.caption || 'Image';
}
