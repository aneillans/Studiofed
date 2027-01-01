import { errorFrom, StudiofedError } from './errors.js';
import { LICENSES } from './licenses.js';
import { refreshTokens } from './oauth.js';
import { normalise, resolve, segment } from './urls.js';
import type {
  Account, Album, AlbumChanges, AlbumChoice, BoostState, LikeState, Comment, FileData, ImageInput, License, NewAlbum, NewPost, Page, Post, PostChanges,
  PostLimits, ProfileChanges, Tokens, Visibility,
} from './types.js';

type Fetch = typeof fetch;

export interface ClientOptions {
  /** The server, such as https://photos.example or photos.example. */
  server: string;
  /** An app's access token, or a personal token from Settings → Apps. */
  accessToken: string;
  /** With `clientId`, lets the client renew an app's access token by itself. */
  refreshToken?: string;
  /** When the access token expires, in milliseconds since 1970 (as {@link Tokens} gives it). */
  expiresAt?: number;
  clientId?: string;
  clientSecret?: string;
  /** Called with new tokens after a refresh. Store them: the old refresh token no longer works. */
  onTokens?: (tokens: Tokens) => void | Promise<void>;
  /** Allows an http:// server other than localhost, for a test or home network. Tokens are then sent unencrypted. */
  allowInsecure?: boolean;
  /** A fetch to use instead of the global one. */
  fetch?: Fetch;
  /** Sent as User-Agent where the runtime allows it. */
  userAgent?: string;
}

interface RequestOptions {
  method?: string;
  query?: Record<string, string | number | undefined>;
  json?: unknown;
  form?: FormData;
}

// Renew this long before the access token expires, so a request doesn't go out with one about to lapse.
const REFRESH_MARGIN_MS = 30_000;

/**
 * A client for one account on a Studiofed server.
 *
 * ```ts
 * const studiofed = new Studiofed({ server: 'photos.example', accessToken: process.env.STUDIOFED_TOKEN! });
 * const post = await studiofed.posts.create({ images: [{ data: bytes, filename: 'sunset.jpg', altText: 'Sunset' }], license: 'cc-by' });
 * ```
 */
export class Studiofed {
  readonly server: string;
  readonly posts: Posts;
  readonly albums: Albums;
  readonly comments: Comments;
  readonly follows: Follows;
  readonly timelines: Timelines;
  readonly profile: Profile;
  /** The licences a post can carry. */
  readonly licenses: readonly License[] = LICENSES;

  #tokens: Tokens;
  #refreshing: Promise<void> | undefined;
  readonly #options: ClientOptions;
  readonly #fetch: Fetch;

  constructor(options: ClientOptions) {
    if (!options.accessToken) throw new TypeError('accessToken is required.');
    this.server = normalise(options.server, options.allowInsecure);
    this.#options = options;
    this.#fetch = options.fetch ?? globalThis.fetch.bind(globalThis);
    this.#tokens = {
      accessToken: options.accessToken,
      ...(options.refreshToken ? { refreshToken: options.refreshToken } : {}),
      ...(options.expiresAt ? { expiresAt: options.expiresAt } : {}),
    };
    this.posts = new Posts(this);
    this.albums = new Albums(this);
    this.comments = new Comments(this);
    this.follows = new Follows(this);
    this.timelines = new Timelines(this);
    this.profile = new Profile(this);
  }

  /** The tokens in use, including any the client renewed. */
  get tokens(): Tokens {
    return { ...this.#tokens };
  }

  /** The account the token acts for. Needs the `profile` or `read` scope. */
  me(): Promise<Account> {
    return this.request('/api/auth/me');
  }

  /** What a new post may hold on this server. Needs `read` or `write:posts`. */
  limits(): Promise<PostLimits> {
    return this.request('/api/images/limits');
  }

  /**
   * Sends a request to the API with the token, renewing it first if needed. Answers the parsed JSON body. `path` is on
   * this server: an address anywhere else is refused, as the token would go with it.
   */
  async request<T>(path: string, options: RequestOptions = {}): Promise<T> {
    const url = resolve(path, this.server);
    for (const [key, value] of Object.entries(options.query ?? {})) {
      if (value !== undefined) url.searchParams.set(key, String(value));
    }

    if (this.#canRefresh() && this.#tokens.expiresAt !== undefined && this.#tokens.expiresAt - REFRESH_MARGIN_MS <= Date.now()) {
      await this.refresh();
    }

    const used = this.#tokens.accessToken;
    let response = await this.#send(url, options);
    if (response.status === 401 && this.#canRefresh()) {
      // Another request may have renewed the token while this one was on its way. Renewing again would replace the
      // token that request is using. A renewal still running is waited for, so its tokens are stored before they're used.
      if (this.#refreshing || this.#tokens.accessToken === used) await this.refresh();
      response = await this.#send(url, options);
    }

    if (!response.ok) throw await errorFrom(response);
    if (response.status === 204) return undefined as T;
    const text = await response.text();
    return (text ? JSON.parse(text) : undefined) as T;
  }

  /** Renews the access token with the refresh token. Requests do this by themselves when needed. */
  refresh(): Promise<void> {
    if (!this.#canRefresh()) {
      return Promise.reject(new StudiofedError('Refreshing needs refreshToken and clientId.', 0));
    }

    // Several requests finding the token expired share one refresh.
    this.#refreshing ??= (async () => {
      try {
        const tokens = await refreshTokens(this.server, {
          clientId: this.#options.clientId!,
          refreshToken: this.#tokens.refreshToken!,
          ...(this.#options.clientSecret ? { clientSecret: this.#options.clientSecret } : {}),
          fetch: this.#fetch,
          ...(this.#options.allowInsecure ? { allowInsecure: true } : {}),
        });
        this.#tokens = tokens;
        await this.#options.onTokens?.({ ...tokens });
      } finally {
        this.#refreshing = undefined;
      }
    })();
    return this.#refreshing;
  }

  #canRefresh(): boolean {
    return Boolean(this.#tokens.refreshToken && this.#options.clientId);
  }

  #send(url: URL, options: RequestOptions): Promise<Response> {
    const headers: Record<string, string> = { Authorization: `Bearer ${this.#tokens.accessToken}`, Accept: 'application/json' };
    if (this.#options.userAgent) headers['User-Agent'] = this.#options.userAgent;
    let body: BodyInit | undefined;
    if (options.form) {
      body = options.form;
    } else if (options.json !== undefined) {
      headers['Content-Type'] = 'application/json';
      body = JSON.stringify(options.json);
    }

    return this.#fetch(url, { method: options.method ?? 'GET', headers, ...(body !== undefined ? { body } : {}) });
  }
}

/**
 * Posts: one to ten images or short videos with a caption. Writing needs `write:posts`; likes need `write:likes`;
 * boosts need `write:boosts`.
 */
export class Posts {
  constructor(private readonly client: Studiofed) {}

  /** Publishes a post and answers it as the server stored it. */
  async create(post: NewPost): Promise<Post> {
    if (!post.images?.length) throw new TypeError('A post needs at least one image.');
    const form = new FormData();
    form.set('caption', post.caption ?? '');
    post.images.forEach((image, index) => {
      form.append('files', toBlob(image), image.filename ?? `image-${index + 1}`);
      form.append('altTexts', image.altText ?? '');
    });
    if (post.visibility) form.set('visibility', post.visibility);
    for (const tag of post.tags ?? []) form.append('tags', tag);
    if (post.sensitive !== undefined) form.set('sensitive', String(post.sensitive));
    if (post.contentWarning) form.set('contentWarning', post.contentWarning);
    if (post.license) form.set('license', post.license);

    // The server answers with the post itself, so a token with write:posts but not read can post. Servers before that
    // answered only the id, which needs a read back.
    const created = await this.client.request<Post | { id: string }>('/api/images', { method: 'POST', form });
    return 'media' in created ? created : this.get(created.id);
  }

  async get(id: string): Promise<Post> {
    return this.client.request(`/api/images/${segment(id)}`);
  }

  /** Changes a post you own. Fields left out stay as they are. */
  async update(id: string, changes: PostChanges): Promise<Post> {
    return this.client.request(`/api/images/${segment(id)}`, { method: 'PATCH', json: changes });
  }

  async delete(id: string): Promise<void> {
    return this.client.request(`/api/images/${segment(id)}`, { method: 'DELETE' });
  }

  /** Public posts on this server, newest first, optionally with a tag. */
  async list(options: Page & { tag?: string } = {}): Promise<Post[]> {
    return this.client.request('/api/images', { query: { ...page(options), tag: options.tag } });
  }

  /**
   * An account's posts that the token's account may see. With `boosts`, the posts they boosted are mixed in, each
   * with `boostedBy`; page on from the last post's `boostedUtc ?? createdUtc`.
   */
  async byUser(username: string, options: Page & { boosts?: boolean } = {}): Promise<Post[]> {
    return this.client.request(`/api/images/user/${segment(username)}`, {
      query: { ...page(options), boosts: options.boosts ? 'true' : undefined },
    });
  }

  /** Likes a post. `remote` for a post from another server, whose author's server is told. */
  async like(id: string, options: { remote?: boolean } = {}): Promise<LikeState> {
    return this.client.request(`${postPath(id, options.remote)}/like`, { method: 'POST' });
  }

  async unlike(id: string, options: { remote?: boolean } = {}): Promise<LikeState> {
    return this.client.request(`${postPath(id, options.remote)}/like`, { method: 'DELETE' });
  }

  /**
   * Boosts a public or unlisted post, your own included, to your followers. `remote` for a post from another server,
   * whose author's server is told. Boosting twice keeps one boost; unboost and boost again to put it back at the top.
   */
  async boost(id: string, options: { remote?: boolean } = {}): Promise<BoostState> {
    return this.client.request(`${postPath(id, options.remote)}/boost`, { method: 'POST' });
  }

  async unboost(id: string, options: { remote?: boolean } = {}): Promise<BoostState> {
    return this.client.request(`${postPath(id, options.remote)}/boost`, { method: 'DELETE' });
  }
}

/** Albums. Writing needs `write:albums`. */
export class Albums {
  constructor(private readonly client: Studiofed) {}

  /** The token's account's hand-filled albums, for choosing where a post goes. With `postId`, says whether each holds it. */
  async mine(options: { postId?: string } = {}): Promise<AlbumChoice[]> {
    return this.client.request('/api/albums/mine', { query: { postId: options.postId } });
  }

  async byUser(username: string): Promise<Album[]> {
    return this.client.request(`/api/albums/user/${segment(username)}`);
  }

  async get(id: string): Promise<Album> {
    return this.client.request(`/api/albums/${segment(id)}`);
  }

  /** The album's posts: a hand-filled album in its order, a tag album newest first. */
  async posts(id: string, options: Page & { after?: number } = {}): Promise<Post[]> {
    return this.client.request(`/api/albums/${segment(id)}/posts`, { query: { ...page(options), after: options.after } });
  }

  async create(album: NewAlbum): Promise<Album> {
    return this.client.request('/api/albums', { method: 'POST', json: { kind: 'manual', ...album } });
  }

  async update(id: string, changes: AlbumChanges): Promise<Album> {
    return this.client.request(`/api/albums/${segment(id)}`, { method: 'PUT', json: changes });
  }

  /** Deletes the album. Its posts stay. */
  async delete(id: string): Promise<void> {
    return this.client.request(`/api/albums/${segment(id)}`, { method: 'DELETE' });
  }

  /** Adds one of your posts to a hand-filled album, at the end. */
  async addPost(id: string, postId: string): Promise<void> {
    return this.client.request(`/api/albums/${segment(id)}/posts`, { method: 'POST', json: { postId } });
  }

  async removePost(id: string, postId: string): Promise<void> {
    return this.client.request(`/api/albums/${segment(id)}/posts/${segment(postId)}`, { method: 'DELETE' });
  }

  /** Puts a hand-filled album's posts in this order. List every post in it. */
  async reorder(id: string, postIds: string[]): Promise<void> {
    return this.client.request(`/api/albums/${segment(id)}/order`, { method: 'PUT', json: { postIds } });
  }
}

/** Comments on posts. Writing needs `write:comments`. */
export class Comments {
  constructor(private readonly client: Studiofed) {}

  /** A post's comments. `remote` for a post from another server (as timelines mark them). */
  async list(postId: string, options: { remote?: boolean } = {}): Promise<Comment[]> {
    return this.client.request(`${postPath(postId, options.remote)}/comments`);
  }

  /**
   * Comments on a post. `visibility` says who can read it: `followers` are yours, and `private` is only the post's
   * author and the people the comment mentions. Left out it's as visible as the post, and it's never wider.
   */
  async add(
    postId: string,
    content: string,
    options: { contentWarning?: string; visibility?: Visibility; remote?: boolean } = {},
  ): Promise<Comment> {
    return this.client.request(`${postPath(postId, options.remote)}/comments`, {
      method: 'POST',
      json: {
        content,
        ...(options.contentWarning ? { contentWarning: options.contentWarning } : {}),
        ...(options.visibility ? { visibility: options.visibility } : {}),
      },
    });
  }

  /** Deletes your comment, or one on your post. */
  async delete(commentId: string): Promise<void> {
    return this.client.request(`/api/comments/${segment(commentId)}`, { method: 'DELETE' });
  }
}

export interface AccountCard {
  handle: string;
  state?: string;
  avatarUrl?: string | null;
  /** The wide picture across the top of their profile, or null. */
  headerUrl?: string | null;
  [key: string]: unknown;
}

/** Following accounts here and on other servers. Writing needs `write:follows`. */
export class Follows {
  constructor(private readonly client: Studiofed) {}

  /** The accounts the token's account follows. */
  async list(): Promise<AccountCard[]> {
    return this.client.request('/api/follows');
  }

  /** Finds an account by handle (@name@server) or URL without following it. */
  async lookup(handle: string): Promise<AccountCard> {
    return this.client.request('/api/follows/lookup', { query: { q: handle } });
  }

  async follow(handle: string): Promise<AccountCard> {
    return this.client.request('/api/follows', { method: 'POST', json: { handle } });
  }

  async unfollow(handle: string): Promise<void> {
    return this.client.request('/api/follows', { method: 'DELETE', query: { handle } });
  }
}

/** Timelines. Need `read`. */
export class Timelines {
  constructor(private readonly client: Studiofed) {}

  /** The home feed: posts from accounts the token's account follows. */
  async home(options: Page = {}): Promise<Post[]> {
    return this.client.request('/api/feed', { query: page(options) });
  }

  /** Public posts from this server and others it knows of. */
  async federated(options: Page & { tag?: string } = {}): Promise<Post[]> {
    return this.client.request('/api/timelines/federated', { query: { ...page(options), tag: options.tag } });
  }
}

/** The token's account's profile. Changing it needs `write:profile`; apps can't change the email address. */
export class Profile {
  constructor(private readonly client: Studiofed) {}

  async get(): Promise<Record<string, unknown>> {
    return this.client.request('/api/profile');
  }

  async update(changes: ProfileChanges): Promise<Record<string, unknown>> {
    const body = await this.client.request<Record<string, unknown>>('/api/profile', { method: 'PUT', json: changes });
    return (body?.user as Record<string, unknown> | undefined) ?? body;
  }

  /** Sets the profile picture. The server keeps it as a square, cropped from the centre. Answers the profile. */
  async setAvatar(image: ImageInput): Promise<Record<string, unknown>> {
    return this.#upload('/api/profile/image', image, 'avatar');
  }

  /**
   * Sets the wide picture across the top of the profile, also shown in Mastodon apps and on other servers. The
   * server keeps it at most 1500 pixels wide; 3:1 pictures fit best. Answers the profile.
   */
  async setHeader(image: ImageInput): Promise<Record<string, unknown>> {
    return this.#upload('/api/profile/header', image, 'header');
  }

  /** Removes the profile's header picture. Answers the profile. */
  async removeHeader(): Promise<Record<string, unknown>> {
    const body = await this.client.request<Record<string, unknown>>('/api/profile/header', { method: 'DELETE' });
    return (body?.user as Record<string, unknown> | undefined) ?? body;
  }

  async #upload(path: string, image: ImageInput, name: string): Promise<Record<string, unknown>> {
    const form = new FormData();
    form.set('file', toBlob(image), image.filename ?? name);
    const body = await this.client.request<Record<string, unknown>>(path, { method: 'POST', form });
    return (body?.user as Record<string, unknown> | undefined) ?? body;
  }
}

function page(options: Page): Record<string, string | number | undefined> {
  return {
    limit: options.limit,
    before: options.before instanceof Date ? options.before.toISOString() : options.before,
  };
}

function postPath(postId: string, remote?: boolean): string {
  return `/api/${remote ? 'remote-posts' : 'images'}/${segment(postId)}`;
}

function toBlob(image: ImageInput): Blob {
  const data: FileData = image.data;
  if (data instanceof Blob) return data;
  const bytes = data instanceof Uint8Array ? data : new Uint8Array(data);
  return new Blob([bytes as Uint8Array<ArrayBuffer>], image.type ? { type: image.type } : {});
}
