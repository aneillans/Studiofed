/**
 * Who can see a post. `followers`: approved followers. `private`: only you. This isn't Mastodon's `private`, which means
 * followers only. Left out of a new post, it's public. Answers spell these as {@link PostVisibility}.
 */
export type Visibility = 'public' | 'unlisted' | 'followers' | 'private';

/** Who can see a post, as the server answers it. `FollowersOnly` is sent as `followers`; `Private` is only its owner. */
export type PostVisibility = 'Public' | 'Unlisted' | 'FollowersOnly' | 'Private';

/** One of these, or a value a newer server has added. */
export type OpenUnion<T extends string> = T | (string & {});

/** A licence code. See {@link LICENSES}. */
export type LicenseCode =
  | 'all-rights-reserved'
  | 'public-domain'
  | 'cc0'
  | 'cc-by'
  | 'cc-by-sa'
  | 'cc-by-nc'
  | 'cc-by-nc-sa'
  | 'cc-by-nd'
  | 'cc-by-nc-nd';

/** A permission an app asks for. `write` covers every `write:*`; `read` covers `profile`. */
export type Scope =
  | 'read'
  | 'profile'
  | 'write'
  | 'write:posts'
  | 'write:albums'
  | 'write:comments'
  | 'write:likes'
  | 'write:boosts'
  | 'write:follows'
  | 'write:profile';

export interface License {
  code: LicenseCode;
  name: string;
  label: string;
  url: string;
}

export interface Exif {
  [key: string]: unknown;
}

export interface Media {
  id: string;
  url: string;
  width: number | null;
  height: number | null;
  blurHash: string | null;
  altText: string | null;
  animated: boolean;
  exif: Exif | null;
}

/** A custom emoji. Its image stands in for `:shortcode:` in the text it came with. The URLs are paths on the server. */
export interface Emoji {
  shortcode: string;
  url: string;
  /** A still copy when the image is animated, otherwise the same as `url`. */
  staticUrl: string;
}

/** A handle in some text and whose it is: `written` is as it stands there, `handle` the whole @name@server. */
export interface Mention {
  written: string;
  handle: string;
}

/** What posts from here and from other servers have in common. */
export interface BasePost {
  id: string;
  avatarUrl: string | null;
  /** Empty when the post has none. */
  caption: string;
  altText: string | null;
  sensitive: boolean;
  contentWarning: string | null;
  /** The custom emoji in the caption, content warning and author's name. */
  emojis: Emoji[];
  tags: string[];
  createdUtc: string;
  updatedUtc: string | null;
  width: number | null;
  height: number | null;
  blurHash: string | null;
  animated: boolean;
  mediaCount: number;
  likeCount: number;
  likedByMe: boolean;
  boostCount: number;
  boostedByMe: boolean;
  /** In a feed or a profile listed with boosts, who boosted the post into it. */
  boostedBy: BoostedBy | null;
  /** When they did. That's the post's place in the list, rather than `createdUtc`. */
  boostedUtc: string | null;
}

/** A post on this server. The top-level size, alt text and URL describe its first image; `media` lists them all. */
export interface LocalPost extends BasePost {
  /** Never there: what tells it from a {@link RemotePost}. */
  remote?: false;
  username: string | null;
  displayName: string | null;
  visibility: PostVisibility;
  license: License;
  exif: Exif | null;
  mediaUrl: string;
  media: Media[];
  /** For one of your own posts, got by itself: whether another server has been sent it. Otherwise null. */
  federated: boolean | null;
  /** In a hand-filled album's posts, where the post sits. */
  albumPosition?: number | null;
}

export type RemoteMediaKind = 'image' | 'video' | 'audio' | 'other' | 'gif';

export interface RemoteMedia {
  id: string;
  /** On the author's server. Null when this server hides that server's media. */
  url: string | null;
  width: number | null;
  height: number | null;
  blurHash: string | null;
  altText: string | null;
  /** `gif` is a silent MP4, which is how Mastodon sends one. */
  kind: OpenUnion<RemoteMediaKind>;
  animated: boolean;
  exif: null;
}

/** A post from another server. Likes and boosts count only people here. */
export interface RemotePost extends BasePost {
  remote: true;
  /** name@server. */
  username: string;
  displayName: string;
  /** The author's server. */
  domain: string;
  /** The post's own page on that server. */
  url: string;
  /** The handles in the caption: a bare @name there is someone on the author's server. */
  mentions: Mention[];
  visibility: 'Public' | 'Unlisted' | 'FollowersOnly';
  /** Null when its server doesn't say. */
  license: License | null;
  exif: null;
  /** Null when `mediaHidden`, or when the post has no media. */
  mediaUrl: string | null;
  mediaKind: OpenUnion<RemoteMediaKind> | null;
  /** This server hides the author's server's media: link to `url` instead. */
  mediaHidden: boolean;
  media: RemoteMedia[];
}

/** A post from here or elsewhere. Check `post.remote` to tell which. */
export type Post = LocalPost | RemotePost;

/** A post, or a local post's id. */
export type PostRef = string | Pick<Post, 'id' | 'remote'>;

export interface Album {
  id: string;
  username: string | null;
  title: string;
  description: string;
  /** `manual`: posts added by hand. `tags`: every post carrying all of `tags`. */
  kind: 'manual' | 'tags';
  tags: string[];
  postCount: number;
  cover: LocalPost | null;
  isOwner: boolean;
  createdUtc: string;
  updatedUtc: string;
}

/** One of your hand-filled albums, from `albums.mine()`. */
export interface AlbumChoice {
  id: string;
  title: string;
  /** Whether it holds the post asked about; false when none was. */
  containsPost: boolean;
}

/** Someone who boosted a post. `handle` is user@server for someone elsewhere, the bare username for someone here. */
export interface BoostedBy {
  handle: string;
  displayName: string;
  /** The custom emoji in the name. */
  emojis: Emoji[];
  avatarUrl: string | null;
  profileUrl: string;
}

export interface BoostState {
  boostCount: number;
  boostedByMe: boolean;
}

export interface LikeState {
  likeCount: number;
  likedByMe: boolean;
}

export interface Comment {
  id: string;
  /** `local` for this server's accounts, `remote` for others'. */
  kind: 'local' | 'remote';
  handle: string;
  username: string | null;
  displayName: string | null;
  avatarUrl: string | null;
  profileUrl: string | null;
  content: string;
  contentWarning: string | null;
  /** The custom emoji in the comment, its warning and its author's name. */
  emojis: Emoji[];
  url: string | null;
  createdUtc: string;
  /** Who can read it, in the server's casing. `Private`: the post's author and the people it mentions. */
  visibility: PostVisibility;
  [key: string]: unknown;
}

/** The signed-in account, as GET /api/auth/me returns it. */
export interface Account {
  id: string;
  username: string;
  displayName?: string | null;
  /** The profile picture's address on the server, or null. */
  iconUrl?: string | null;
  /** The wide picture across the top of the profile, or null. */
  headerUrl?: string | null;
  defaultLicense: LicenseCode;
  markSensitiveByDefault: boolean;
  [key: string]: unknown;
}

export interface PostLimits {
  maxImagesPerPost: number;
  maxFileBytes: number;
  maxCaptionLength: number;
  maxAltTextLength: number;
}

/** File content: a Blob or File, or raw bytes. */
export type FileData = Blob | ArrayBuffer | Uint8Array;

export interface ImageInput {
  data: FileData;
  /** Sent as the file's name; a File's own name unless given. The server reads the file itself to tell what it is. */
  filename?: string;
  /** MIME type, such as image/jpeg, for raw bytes or a Blob without one. A Blob that has a type keeps it. */
  type?: string;
  /** Describes the image for people who can't see it. */
  altText?: string;
}

export interface NewPost {
  /** 1 to the server's maxImagesPerPost (10 by default). Images or short videos. */
  images: ImageInput[];
  caption?: string;
  visibility?: Visibility;
  /** Without the #. Hashtags in the caption are picked up as well. */
  tags?: string[];
  sensitive?: boolean;
  /** Shown over the post until opened. Implies sensitive. */
  contentWarning?: string;
  /** Left out, the post takes the account's default licence. */
  license?: LicenseCode;
}

export interface PostChanges {
  caption?: string;
  /** The first image's alt text. An empty string clears it. */
  altText?: string;
  /** Alt text for any image, by media id. */
  media?: { id: string; altText: string | null }[];
  tags?: string[];
  visibility?: Visibility;
  sensitive?: boolean;
  /** An empty string clears it. */
  contentWarning?: string;
  license?: LicenseCode;
}

export interface NewAlbum {
  title: string;
  description?: string;
  /** Default `manual`. A `tags` album needs `tags`. It can't be changed later. */
  kind?: 'manual' | 'tags';
  tags?: string[];
}

export interface AlbumChanges {
  title?: string;
  description?: string;
  tags?: string[];
}

export interface Page {
  limit?: number;
  /**
   * Posts placed before this time. To go on by hand, give the last post's `boostedUtc ?? createdUtc` as the string it
   * is, as a Date drops its microseconds. The `…Pages` methods do it for you, and skip nothing.
   */
  before?: string | Date;
}

export type WatermarkPosition = 'bottom-right' | 'bottom-left' | 'bottom-center';
export type WatermarkStyle = 'strip' | 'box' | 'shadow';
export type WatermarkSize = 'small' | 'medium' | 'large';

/** Fields left out stay as they are. */
export interface ProfileChanges {
  displayName?: string;
  summary?: string;
  manuallyApprovesFollowers?: boolean;
  /** Show images marked sensitive straight away, in the web app. */
  showSensitiveMedia?: boolean;
  /** Show what's behind a content warning straight away, in the web app. */
  expandContentWarnings?: boolean;
  /** Play animated images by themselves, in the web app. */
  autoPlayAnimations?: boolean;
  markSensitiveByDefault?: boolean;
  defaultLicense?: LicenseCode;
  watermarkLicense?: boolean;
  watermarkHandle?: boolean;
  watermarkPosition?: WatermarkPosition;
  watermarkStyle?: WatermarkStyle;
  watermarkSize?: WatermarkSize;
}

/** The token's account's profile and settings. */
export interface ProfileDetails {
  id: string;
  username: string;
  email: string | null;
  isAdmin: boolean;
  /** An admin or a moderator. */
  isStaff: boolean;
  role: OpenUnion<'User' | 'Moderator' | 'Admin'>;
  /** The profile picture's address on the server, or null. */
  iconUrl: string | null;
  /** The wide picture across the top of the profile, or null. */
  headerUrl: string | null;
  displayName: string;
  summary: string;
  manuallyApprovesFollowers: boolean;
  showSensitiveMedia: boolean;
  expandContentWarnings: boolean;
  autoPlayAnimations: boolean;
  markSensitiveByDefault: boolean;
  defaultLicense: LicenseCode;
  watermarkLicense: boolean;
  watermarkHandle: boolean;
  watermarkPosition: OpenUnion<WatermarkPosition>;
  watermarkStyle: OpenUnion<WatermarkStyle>;
  watermarkSize: OpenUnion<WatermarkSize>;
}

/** An account, and whether the token's account follows it. */
export interface AccountCard {
  kind: 'local' | 'remote';
  /** @name@server. */
  handle: string;
  username: string;
  displayName: string;
  summary: string;
  /** The handles in the summary: a bare @name there is someone on the account's server. */
  mentions: Mention[];
  /** The custom emoji in the name and summary. */
  emojis: Emoji[];
  avatarUrl: string | null;
  /** The wide picture across the top of their profile, or null. */
  headerUrl: string | null;
  /** A path on this server for someone here, or their page on their own. */
  profileUrl: string | null;
  manuallyApprovesFollowers: boolean;
  /** Null for the token's own account. */
  state: OpenUnion<'none' | 'pending' | 'following'> | null;
}

/** Tokens from the server. `expiresAt` is a time in milliseconds since 1970; absent for tokens that don't expire. */
export interface Tokens {
  accessToken: string;
  refreshToken?: string;
  expiresAt?: number;
  scope?: string;
}
