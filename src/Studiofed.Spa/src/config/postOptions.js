// Limits and choices shared by the upload and edit forms. Tag rules mirror PostTags on the server.
export const MAX_CAPTION_LENGTH = 2200;
export const MAX_ALT_TEXT_LENGTH = 1500;
export const MAX_COMMENT_LENGTH = 1000;
export const MAX_CONTENT_WARNING_LENGTH = 500;

// The formats the server takes (ImageFormats there). Some browsers give a file of the less common ones no type, so their
// extensions are listed too; the server goes by the file's contents.
export const IMAGE_FORMATS = 'JPEG, PNG, GIF, WebP, AVIF, HEIC or TIFF';
export const IMAGE_EXTENSIONS = ['.jpg', '.jpeg', '.png', '.gif', '.webp', '.avif', '.heic', '.heif', '.tif', '.tiff'];
export const IMAGE_ACCEPT = ['image/*', ...IMAGE_EXTENSIONS].join();

export function mayBeImage(file) {
  const name = file.name.toLowerCase();
  return file.type ? file.type.startsWith('image/') : IMAGE_EXTENSIONS.some(x => name.endsWith(x));
}

export const MAX_TAGS = 10;
export const MAX_TAG_LENGTH = 30;

// Mirrors the server-side tag normalization so the chips show exactly what is saved.
export function normalizeTag(raw) {
  return raw
    .trim()
    .replace(/^#+/, '')
    .toLowerCase()
    .replace(/[^\p{L}\p{N}_]/gu, '')
    .slice(0, MAX_TAG_LENGTH);
}

// Keys are what the API accepts; the API reports Followers back as FollowersOnly (see formatVisibility).
export const VISIBILITY_HINTS = {
  Public: 'Anyone on this server or federated platforms, and appears in Explore.',
  Followers: 'Only people who follow you can see this work.',
  Unlisted: 'Only people with the link can view — hidden from Explore.',
  Private: 'Nobody else can see this work, here or on other servers. People you mention aren’t told.',
};

// What to call a visibility. Mastodon says "private" for followers only, so a post for its author alone isn't called that.
export function visibilityLabel(visibility) {
  return visibility === 'Private' ? 'Only you' : visibility;
}
