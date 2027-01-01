// Compiled against the published types by `npm test`, as an app's code would be.
import type {
  AccountCard, BoostedBy, LocalPost, Media, Mention, Post, ProfileChanges, ProfileDetails, RemoteMedia, RemotePost, Studiofed, Visibility,
} from '../../src/Studiofed.Client/dist/esm/index.js';

// Every field of a type and nothing else. types.test.mjs checks these against shapes.json, and the server's tests check
// its answers against the same file, so neither side can change alone.
type Keys<T> = Record<keyof T, true>;

export const shapes = {
  LocalPost: { altText: true, animated: true, avatarUrl: true, blurHash: true, boostCount: true, boostedBy: true,
    boostedByMe: true, boostedUtc: true, caption: true, contentWarning: true, createdUtc: true, displayName: true,
    emojis: true, exif: true, federated: true, height: true, id: true, license: true, likeCount: true,
    likedByMe: true, media: true, mediaCount: true, mediaUrl: true, sensitive: true, tags: true, updatedUtc: true,
    username: true, visibility: true, width: true } satisfies Keys<Omit<LocalPost, 'remote' | 'albumPosition'>>,
  Media: { altText: true, animated: true, blurHash: true, exif: true, height: true, id: true, url: true, width: true } satisfies Keys<Media>,
  RemotePost: { altText: true, animated: true, avatarUrl: true, blurHash: true, boostCount: true, boostedBy: true,
    boostedByMe: true, boostedUtc: true, caption: true, contentWarning: true, createdUtc: true, displayName: true,
    domain: true, emojis: true, exif: true, height: true, id: true, license: true, likeCount: true, likedByMe: true,
    media: true, mediaCount: true, mediaHidden: true, mediaKind: true, mediaUrl: true, mentions: true, remote: true,
    sensitive: true, tags: true, updatedUtc: true, url: true, username: true, visibility: true, width: true } satisfies Keys<RemotePost>,
  RemoteMedia: { altText: true, animated: true, blurHash: true, exif: true, height: true, id: true, kind: true,
    url: true, width: true } satisfies Keys<RemoteMedia>,
  AccountCard: { avatarUrl: true, displayName: true, emojis: true, handle: true, headerUrl: true, kind: true,
    manuallyApprovesFollowers: true, mentions: true, profileUrl: true, state: true, summary: true, username: true } satisfies Keys<AccountCard>,
  ProfileDetails: { autoPlayAnimations: true, defaultLicense: true, displayName: true, email: true,
    expandContentWarnings: true, headerUrl: true, iconUrl: true, id: true, isAdmin: true, isStaff: true,
    manuallyApprovesFollowers: true, markSensitiveByDefault: true, role: true, showSensitiveMedia: true,
    summary: true, username: true, watermarkHandle: true, watermarkLicense: true, watermarkPosition: true, watermarkSize: true,
    watermarkStyle: true } satisfies Keys<ProfileDetails>,
  Mention: { handle: true, written: true } satisfies Keys<Mention>,
  BoostedBy: { avatarUrl: true, displayName: true, emojis: true, handle: true, profileUrl: true } satisfies
    Keys<BoostedBy>,
};

// The rest is only compiled, never run.
export async function app(api: Studiofed) {
  const timeline: Post[] = await api.timelines.home();
  for (const post of timeline) {
    if (post.remote) {
      post satisfies RemotePost;
      post.license?.name;
      // @ts-expect-error its server may not say what the licence is
      post.license.name;
      // @ts-expect-error this server may hide that server's media
      post.mediaUrl.length;
      post.media.filter(x => x.kind === 'video');
      // @ts-expect-error nobody on another server shares a post with only themselves
      post.visibility === 'Private';
    } else {
      post satisfies LocalPost;
      post.license.name;
      post.mediaUrl.length;
    }
    post.visibility === 'FollowersOnly';
    // @ts-expect-error that's how it's sent, not how it's answered
    post.visibility === 'followers';
    await api.posts.like(post);
    await api.posts.boost(post);
    await api.comments.list(post);
    await api.comments.add(post, 'Lovely');
  }

  // Only local posts, with nothing to narrow.
  (await api.posts.get('id')).license.name;
  (await api.posts.list())[0]?.mediaUrl.length;
  (await api.posts.byUser('alice'))[0]?.license.name;
  (await api.albums.posts('id'))[0]?.license.name;
  (await api.posts.byUser('alice', { boosts: true })) satisfies Post[];

  for await (const posts of api.timelines.homePages()) posts satisfies Post[];
  for await (const posts of api.posts.byUserPages('alice')) posts[0]?.license.name;

  const visibility: Visibility = 'private';
  await api.posts.create({ images: [], visibility });
  const changes: ProfileChanges = { showSensitiveMedia: true, expandContentWarnings: true, autoPlayAnimations: false, watermarkPosition: 'bottom-left' };
  // @ts-expect-error not one the server knows
  changes.watermarkStyle = 'neon';
  const profile = await api.profile.update(changes);
  profile.watermarkStyle === 'box';
  const card = await api.follows.unfollow('@bob@elsewhere.example');
  card.state === 'none' || card.state === 'something newer';
}
