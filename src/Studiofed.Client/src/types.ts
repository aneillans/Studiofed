/** Who can see a post. `followers` and `private` are the same: followers only. */
export type Visibility = 'public' | 'unlisted' | 'followers' | 'private';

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

/** A post. The top-level size, alt text and URL describe its first image; `media` lists them all. */
export interface Post {
  id: string;
  username: string | null;
  displayName: string | null;
  avatarUrl: string | null;
  caption: string;
  altText: string | null;
  /** As the server names it: Public, Unlisted or Private. */
  visibility: string;
  sensitive: boolean;
  contentWarning: string | null;
  /** The custom emoji in the caption, content warning and author's name. */
  emojis: Emoji[];
  license: License;
  tags: string[];
  createdUtc: string;
  updatedUtc: string | null;
  width: number | null;
  height: number | null;
  blurHash: string | null;
  animated: boolean;
  exif: Exif | null;
  mediaUrl: string;
  mediaCount: number;
  likeCount: number;
  likedByMe: boolean;
  boostCount: number;
  boostedByMe: boolean;
  /** In a feed or a profile listed with boosts, who boosted the post into it. */
  boostedBy?: BoostedBy | null;
  boostedUtc?: string | null;
  media: Media[];
  /** In a hand-filled album's posts, where the post sits. */
  albumPosition?: number | null;
}

export interface Album {
  id: string;
  username: string | null;
  title: string;
  description: string;
  /** `manual`: posts added by hand. `tags`: every post carrying all of `tags`. */
  kind: 'manual' | 'tags';
  tags: string[];
  postCount: number;
  cover: Post | null;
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
  /** Who can read it, in the server's casing. */
  visibility: 'Public' | 'Unlisted' | 'FollowersOnly' | 'Private';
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
  /** Sent as the file's name. The server reads the file itself to tell what it is. */
  filename?: string;
  /** MIME type for raw bytes, such as image/jpeg. A Blob keeps its own. */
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
  /** Posts older than this (an ISO time, or a Date), for the next page. */
  before?: string | Date;
}

export interface ProfileChanges {
  displayName?: string;
  summary?: string;
  manuallyApprovesFollowers?: boolean;
  markSensitiveByDefault?: boolean;
  defaultLicense?: LicenseCode;
  watermarkLicense?: boolean;
  watermarkHandle?: boolean;
  watermarkPosition?: string;
  watermarkStyle?: string;
  watermarkSize?: string;
}

/** Tokens from the server. `expiresAt` is a time in milliseconds since 1970; absent for tokens that don't expire. */
export interface Tokens {
  accessToken: string;
  refreshToken?: string;
  expiresAt?: number;
  scope?: string;
}
