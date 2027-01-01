import { StudiofedError } from './errors.js';
import { exchange, parse, TIMEOUT_MS, waitFor, type Answer, type CallOptions } from './http.js';
import { LICENSES } from './licenses.js';
import { refreshTokens } from './oauth.js';
import { normalise, resolve, segment } from './urls.js';
import type {
  Account, AccountCard, Album, AlbumChanges, AlbumChoice, BoostState, Comment, FileData, ImageInput, License, LikeState, LocalPost, NewAlbum, NewPost, Page,
  Post, PostChanges, PostLimits, PostRef, ProfileChanges, ProfileDetails, Tokens, Visibility,
} from './types.js';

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
  /**
   * Called with new tokens after a refresh. Finish storing them before it resolves: the old ones end when the new ones
   * are first used, so requests wait for it. Don't make requests with this client from it, as they would wait for it too.
   * If it throws, the request that needed the tokens fails with code `token_storage_failed`, and it's called again with
   * the same tokens before the next. `tokens` has them meanwhile. Processes that share one refresh token need a lock
   * around refreshing, or they sign each other out.
   */
  onTokens?: (tokens: Tokens) => void | Promise<void>;
  /** Allows an http:// server other than localhost, for a test or home network. Tokens are then sent unencrypted. */
  allowInsecure?: boolean;
  /** A fetch to use instead of the global one. */
  fetch?: typeof fetch;
  /**
   * Milliseconds to wait for each answer, where a call doesn't say; 0 for no limit. A minute unless given. Uploads
   * have no limit of their own, as how long they take depends on the connection.
   */
  timeout?: number;
  /** Sent as User-Agent where the runtime allows it. */
  userAgent?: string;
}

export interface RequestOptions extends CallOptions {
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
  // The tokens in use haven't been stored by onTokens yet.
  #unsaved = false;
  readonly #options: ClientOptions;

  constructor(options: ClientOptions) {
    if (!options.accessToken) throw new TypeError('accessToken is required.');
    this.server = normalise(options.server, options.allowInsecure);
    this.#options = options;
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
  me(options: CallOptions = {}): Promise<Account> {
    return this.request('/api/auth/me', call(options));
  }

  /** What a new post may hold on this server. Needs `read` or `write:posts`. */
  limits(options: CallOptions = {}): Promise<PostLimits> {
    return this.request('/api/images/limits', call(options));
  }

  /**
   * Sends a request to the API with the token, renewing it first if needed. Answers the parsed JSON body. `path` is on
   * this server: an address anywhere else is refused, as the token would go with it. Throws a {@link StudiofedError} if
   * there's no answer or the server refuses; a call given up with `signal` rejects with the signal's reason.
   */
  async request<T>(path: string, options: RequestOptions = {}): Promise<T> {
    return parse(await this.#answer(path, options)) as T;
  }

  /**
   * A list of posts a page at a time, for `for await (const posts of …)`. It goes on from where the server says, so
   * nothing is skipped, and gives each post once. The resources' `…Pages` methods are this for their lists.
   */
  async *pages<T extends Post>(path: string, options: RequestOptions = {}): AsyncGenerator<T[], void, undefined> {
    const seen = new Set<string>();
    let linked = false;
    for (let next: { path: string; options: RequestOptions } | undefined = { path, options }; next;) {
      const answer = await this.#answer(next.path, next.options);
      const posts = parse(answer) as T[];
      const fresh = posts.filter(x => !seen.has(x.id));
      for (const x of fresh) seen.add(x.id);
      if (fresh.length > 0) yield fresh;

      const link = /<([^>]*)>\s*;\s*rel="?next"?/.exec(answer.response.headers.get('Link') ?? '')?.[1];
      const last = posts.at(-1);
      if (link) {
        linked = true;
        next = { path: link, options: call(options) };
      } else if (linked || !last) {
        next = undefined;
      } else {
        // An older server sends no Link, so its list is over when a page is empty.
        const position = (last as Partial<LocalPost>).albumPosition;
        const cursor = typeof position === 'number' ? { after: position } : { before: last.boostedUtc ?? last.createdUtc };
        next = { path, options: { ...options, query: { ...options.query, ...cursor } } };
      }
    }
  }

  async #answer(path: string, options: RequestOptions): Promise<Answer> {
    const url = resolve(path, this.server);
    for (const [key, value] of Object.entries(options.query ?? {})) {
      if (value !== undefined) url.searchParams.set(key, String(value));
    }

    if (this.#unsaved || (this.#canRefresh() && this.#expired())) {
      await waitFor(this.refresh(), options.signal);
    }

    const used = this.#tokens.accessToken;
    let answer = await this.#send(url, options);
    if (answer.response.status === 401 && this.#canRefresh()) {
      // Another request may have renewed the token while this one was on its way. Renewing again would replace the
      // token that request is using. New tokens are waited for until they're stored, as using them ends the old ones.
      if (this.#refreshing || this.#unsaved || this.#tokens.accessToken === used) await waitFor(this.refresh(), options.signal);
      answer = await this.#send(url, options);
    }

    return answer;
  }

  /**
   * Renews the access token with the refresh token. Requests do this by themselves when needed. If `onTokens` couldn't
   * store the last new tokens, it's given those again instead.
   */
  refresh(): Promise<void> {
    if (!this.#canRefresh()) {
      return Promise.reject(new StudiofedError('Refreshing needs refreshToken and clientId.', 0));
    }

    // Several requests finding the token expired share one refresh.
    this.#refreshing ??= (async () => {
      try {
        if (!this.#unsaved || this.#expired()) {
          this.#tokens = await refreshTokens(this.server, {
            clientId: this.#options.clientId!,
            refreshToken: this.#tokens.refreshToken!,
            ...(this.#options.clientSecret ? { clientSecret: this.#options.clientSecret } : {}),
            ...(this.#options.fetch ? { fetch: this.#options.fetch } : {}),
            // Always limited, and by no one call's signal: every request that needs the new token waits for it.
            timeout: this.#options.timeout || TIMEOUT_MS,
            ...(this.#options.allowInsecure ? { allowInsecure: true } : {}),
          });
          this.#unsaved = this.#options.onTokens !== undefined;
        }
        if (this.#unsaved) await this.#store();
      } finally {
        this.#refreshing = undefined;
      }
    })();
    return this.#refreshing;
  }

  async #store(): Promise<void> {
    try {
      await this.#options.onTokens?.(this.tokens);
      this.#unsaved = false;
    } catch (cause) {
      throw new StudiofedError("onTokens couldn't store the new tokens, so the request wasn't sent.", 0, 'token_storage_failed', undefined, { cause });
    }
  }

  #expired(): boolean {
    return this.#tokens.expiresAt !== undefined && this.#tokens.expiresAt - REFRESH_MARGIN_MS <= Date.now();
  }

  #canRefresh(): boolean {
    return Boolean(this.#tokens.refreshToken && this.#options.clientId);
  }

  #send(url: URL, options: RequestOptions): Promise<Answer> {
    const headers: Record<string, string> = { Authorization: `Bearer ${this.#tokens.accessToken}`, Accept: 'application/json' };
    if (this.#options.userAgent) headers['User-Agent'] = this.#options.userAgent;
    let body: BodyInit | undefined;
    if (options.form) {
      body = options.form;
    } else if (options.json !== undefined) {
      headers['Content-Type'] = 'application/json';
      body = JSON.stringify(options.json);
    }

    return exchange(url, { method: options.method ?? 'GET', headers, ...(body !== undefined ? { body } : {}) }, {
      ...(this.#options.fetch ? { fetch: this.#options.fetch } : {}),
      ...(options.signal ? { signal: options.signal } : {}),
      timeout: options.timeout ?? (options.form ? 0 : this.#options.timeout ?? TIMEOUT_MS),
    });
  }
}

/**
 * Posts: one to ten images or short videos with a caption. Writing needs `write:posts`; likes need `write:likes`;
 * boosts need `write:boosts`.
 */
export class Posts {
  constructor(private readonly client: Studiofed) {}

  /** Publishes a post and answers it as the server stored it. */
  async create(post: NewPost, options: CallOptions = {}): Promise<LocalPost> {
    if (!post.images?.length) throw new TypeError('A post needs at least one image.');
    const form = new FormData();
    form.set('caption', post.caption ?? '');
    post.images.forEach((image, index) => {
      form.append('files', toBlob(image), filename(image, `image-${index + 1}`));
      form.append('altTexts', image.altText ?? '');
    });
    if (post.visibility) form.set('visibility', post.visibility);
    for (const tag of post.tags ?? []) form.append('tags', tag);
    if (post.sensitive !== undefined) form.set('sensitive', String(post.sensitive));
    if (post.contentWarning) form.set('contentWarning', post.contentWarning);
    if (post.license) form.set('license', post.license);

    // The server answers with the post itself, so a token with write:posts but not read can post. Servers before that
    // answered only the id, which needs a read back.
    const created = await this.client.request<LocalPost | { id: string }>('/api/images', { ...call(options), method: 'POST', form });
    return 'media' in created ? created : this.get(created.id, options);
  }

  async get(id: string, options: CallOptions = {}): Promise<LocalPost> {
    return this.client.request(`/api/images/${segment(id)}`, call(options));
  }

  /** Changes a post you own. Fields left out stay as they are. */
  async update(id: string, changes: PostChanges, options: CallOptions = {}): Promise<LocalPost> {
    return this.client.request(`/api/images/${segment(id)}`, { ...call(options), method: 'PATCH', json: changes });
  }

  async delete(id: string, options: CallOptions = {}): Promise<void> {
    return this.client.request(`/api/images/${segment(id)}`, { ...call(options), method: 'DELETE' });
  }

  /** Public posts on this server, newest first, optionally with a tag. */
  async list(options: CallOptions & Page & { tag?: string } = {}): Promise<LocalPost[]> {
    return this.client.request('/api/images', { ...call(options), query: { ...page(options), tag: options.tag } });
  }

  /** All of {@link list}, a page at a time. */
  listPages(options: CallOptions & Page & { tag?: string } = {}): AsyncGenerator<LocalPost[], void, undefined> {
    return this.client.pages('/api/images', { ...call(options), query: { ...page(options), tag: options.tag } });
  }

  /**
   * An account's posts that the token's account may see. With `boosts`, the posts they boosted are mixed in, each
   * with `boostedBy`, placed by when they were boosted.
   */
  async byUser(username: string, options?: CallOptions & Page & { boosts?: false }): Promise<LocalPost[]>;
  async byUser(username: string, options: CallOptions & Page & { boosts?: boolean }): Promise<Post[]>;
  async byUser(username: string, options: CallOptions & Page & { boosts?: boolean } = {}): Promise<Post[]> {
    return this.client.request(`/api/images/user/${segment(username)}`, {
      ...call(options),
      query: { ...page(options), boosts: options.boosts ? 'true' : undefined },
    });
  }

  /** All of {@link byUser}, a page at a time. */
  byUserPages(username: string, options?: CallOptions & Page & { boosts?: false }): AsyncGenerator<LocalPost[], void, undefined>;
  byUserPages(username: string, options: CallOptions & Page & { boosts?: boolean }): AsyncGenerator<Post[], void, undefined>;
  async *byUserPages(username: string, options: CallOptions & Page & { boosts?: boolean } = {}): AsyncGenerator<Post[], void, undefined> {
    yield* this.client.pages<Post>(`/api/images/user/${segment(username)}`, {
      ...call(options),
      query: { ...page(options), boosts: options.boosts ? 'true' : undefined },
    });
  }

  /**
   * Likes a post: the post itself, or its id, with `remote` if it's from another server. The author's server is told.
   */
  async like(post: PostRef, options: { remote?: boolean } & CallOptions = {}): Promise<LikeState> {
    return this.client.request(`${postPath(post, options.remote)}/like`, { ...call(options), method: 'POST' });
  }

  async unlike(post: PostRef, options: { remote?: boolean } & CallOptions = {}): Promise<LikeState> {
    return this.client.request(`${postPath(post, options.remote)}/like`, { ...call(options), method: 'DELETE' });
  }

  /**
   * Boosts a public or unlisted post, your own included, to your followers: the post itself, or its id, with
   * `remote` if it's from another server. The author's server is told. Boosting twice keeps one boost; unboost and
   * boost again to put it back at the top.
   */
  async boost(post: PostRef, options: { remote?: boolean } & CallOptions = {}): Promise<BoostState> {
    return this.client.request(`${postPath(post, options.remote)}/boost`, { ...call(options), method: 'POST' });
  }

  async unboost(post: PostRef, options: { remote?: boolean } & CallOptions = {}): Promise<BoostState> {
    return this.client.request(`${postPath(post, options.remote)}/boost`, { ...call(options), method: 'DELETE' });
  }
}

/** Albums. Writing needs `write:albums`. */
export class Albums {
  constructor(private readonly client: Studiofed) {}

  /** The token's account's hand-filled albums, for choosing where a post goes. With `postId`, says whether each holds it. */
  async mine(options: { postId?: string } & CallOptions = {}): Promise<AlbumChoice[]> {
    return this.client.request('/api/albums/mine', { ...call(options), query: { postId: options.postId } });
  }

  async byUser(username: string, options: CallOptions = {}): Promise<Album[]> {
    return this.client.request(`/api/albums/user/${segment(username)}`, call(options));
  }

  async get(id: string, options: CallOptions = {}): Promise<Album> {
    return this.client.request(`/api/albums/${segment(id)}`, call(options));
  }

  /** All of {@link posts}, a page at a time. */
  async *postsPages(id: string, options: CallOptions & Page & { after?: number } = {}): AsyncGenerator<LocalPost[], void, undefined> {
    yield* this.client.pages<LocalPost>(`/api/albums/${segment(id)}/posts`, { ...call(options), query: { ...page(options), after: options.after } });
  }

  /**
   * The album's posts: a hand-filled album in its order, a tag album newest first. The next page of a hand-filled one
   * is `after` the last post's `albumPosition`.
   */
  async posts(id: string, options: CallOptions & Page & { after?: number } = {}): Promise<LocalPost[]> {
    return this.client.request(`/api/albums/${segment(id)}/posts`, { ...call(options), query: { ...page(options), after: options.after } });
  }

  async create(album: NewAlbum, options: CallOptions = {}): Promise<Album> {
    return this.client.request('/api/albums', { ...call(options), method: 'POST', json: { kind: 'manual', ...album } });
  }

  async update(id: string, changes: AlbumChanges, options: CallOptions = {}): Promise<Album> {
    return this.client.request(`/api/albums/${segment(id)}`, { ...call(options), method: 'PUT', json: changes });
  }

  /** Deletes the album. Its posts stay. */
  async delete(id: string, options: CallOptions = {}): Promise<void> {
    return this.client.request(`/api/albums/${segment(id)}`, { ...call(options), method: 'DELETE' });
  }

  /** Adds one of your posts to a hand-filled album, at the end. */
  async addPost(id: string, postId: string, options: CallOptions = {}): Promise<void> {
    return this.client.request(`/api/albums/${segment(id)}/posts`, { ...call(options), method: 'POST', json: { postId } });
  }

  async removePost(id: string, postId: string, options: CallOptions = {}): Promise<void> {
    return this.client.request(`/api/albums/${segment(id)}/posts/${segment(postId)}`, { ...call(options), method: 'DELETE' });
  }

  /** Puts a hand-filled album's posts in this order. List every post in it. */
  async reorder(id: string, postIds: string[], options: CallOptions = {}): Promise<void> {
    return this.client.request(`/api/albums/${segment(id)}/order`, { ...call(options), method: 'PUT', json: { postIds } });
  }
}

/** Comments on posts. Writing needs `write:comments`. */
export class Comments {
  constructor(private readonly client: Studiofed) {}

  /** A post's comments: give the post itself, or its id, with `remote` if it's from another server. */
  async list(post: PostRef, options: { remote?: boolean } & CallOptions = {}): Promise<Comment[]> {
    return this.client.request(`${postPath(post, options.remote)}/comments`, call(options));
  }

  /**
   * Comments on a post. `visibility` says who can read it: `followers` are yours, and `private` is only the post's
   * author and the people the comment mentions. Left out it's as visible as the post, and it's never wider.
   */
  async add(
    post: PostRef,
    content: string,
    options: { contentWarning?: string; visibility?: Visibility; remote?: boolean } & CallOptions = {},
  ): Promise<Comment> {
    return this.client.request(`${postPath(post, options.remote)}/comments`, {
      ...call(options),
      method: 'POST',
      json: {
        content,
        ...(options.contentWarning ? { contentWarning: options.contentWarning } : {}),
        ...(options.visibility ? { visibility: options.visibility } : {}),
      },
    });
  }

  /** Deletes your comment, or one on your post. */
  async delete(commentId: string, options: CallOptions = {}): Promise<void> {
    return this.client.request(`/api/comments/${segment(commentId)}`, { ...call(options), method: 'DELETE' });
  }
}

/** Following accounts here and on other servers. Writing needs `write:follows`. */
export class Follows {
  constructor(private readonly client: Studiofed) {}

  /** The accounts the token's account follows. */
  async list(options: CallOptions = {}): Promise<AccountCard[]> {
    return this.client.request('/api/follows', call(options));
  }

  /** Finds an account by handle (@name@server) or URL without following it. */
  async lookup(handle: string, options: CallOptions = {}): Promise<AccountCard> {
    return this.client.request('/api/follows/lookup', { ...call(options), query: { q: handle } });
  }

  async follow(handle: string, options: CallOptions = {}): Promise<AccountCard> {
    return this.client.request('/api/follows', { ...call(options), method: 'POST', json: { handle } });
  }

  async unfollow(handle: string, options: CallOptions = {}): Promise<AccountCard> {
    return this.client.request('/api/follows', { ...call(options), method: 'DELETE', query: { handle } });
  }
}

/** Timelines. Need `read`. */
export class Timelines {
  constructor(private readonly client: Studiofed) {}

  /** All of {@link home}, a page at a time. */
  homePages(options: CallOptions & Page = {}): AsyncGenerator<Post[], void, undefined> {
    return this.client.pages('/api/feed', { ...call(options), query: page(options) });
  }

  /** All of {@link federated}, a page at a time. */
  federatedPages(options: CallOptions & Page & { tag?: string } = {}): AsyncGenerator<Post[], void, undefined> {
    return this.client.pages('/api/timelines/federated', { ...call(options), query: { ...page(options), tag: options.tag } });
  }

  /**
   * The home feed: the token's account's own posts, those of accounts it follows, and what any of them boosted. A
   * boosted post is placed by when it was boosted, so page with {@link homePages} rather than by the last `createdUtc`.
   */
  async home(options: CallOptions & Page = {}): Promise<Post[]> {
    return this.client.request('/api/feed', { ...call(options), query: page(options) });
  }

  /** Public posts from this server and others it knows of. */
  async federated(options: CallOptions & Page & { tag?: string } = {}): Promise<Post[]> {
    return this.client.request('/api/timelines/federated', { ...call(options), query: { ...page(options), tag: options.tag } });
  }
}

/** The token's account's profile. Changing it needs `write:profile`; apps can't change the email address. */
export class Profile {
  constructor(private readonly client: Studiofed) {}

  async get(options: CallOptions = {}): Promise<ProfileDetails> {
    return this.client.request('/api/profile', call(options));
  }

  async update(changes: ProfileChanges, options: CallOptions = {}): Promise<ProfileDetails> {
    const body = await this.client.request<{ user: ProfileDetails }>('/api/profile', { ...call(options), method: 'PUT', json: changes });
    return body.user;
  }

  /** Sets the profile picture. The server keeps it as a square, cropped from the centre. Answers the profile. */
  async setAvatar(image: ImageInput, options: CallOptions = {}): Promise<ProfileDetails> {
    return this.#upload('/api/profile/image', image, 'avatar', options);
  }

  /**
   * Sets the wide picture across the top of the profile, also shown in Mastodon apps and on other servers. The
   * server keeps it at most 1500 pixels wide; 3:1 pictures fit best. Answers the profile.
   */
  async setHeader(image: ImageInput, options: CallOptions = {}): Promise<ProfileDetails> {
    return this.#upload('/api/profile/header', image, 'header', options);
  }

  /** Removes the profile's header picture. Answers the profile. */
  async removeHeader(options: CallOptions = {}): Promise<ProfileDetails> {
    const body = await this.client.request<{ user: ProfileDetails }>('/api/profile/header', { ...call(options), method: 'DELETE' });
    return body.user;
  }

  async #upload(path: string, image: ImageInput, name: string, options: CallOptions): Promise<ProfileDetails> {
    const form = new FormData();
    form.set('file', toBlob(image), filename(image, name));
    const body = await this.client.request<{ user: ProfileDetails }>(path, { ...call(options), method: 'POST', form });
    return body.user;
  }
}

function call(options: CallOptions): CallOptions {
  return {
    ...(options.signal ? { signal: options.signal } : {}),
    ...(options.timeout !== undefined ? { timeout: options.timeout } : {}),
  };
}

function page(options: Page): Record<string, string | number | undefined> {
  return {
    limit: options.limit,
    before: options.before instanceof Date ? options.before.toISOString() : options.before,
  };
}

function postPath(post: PostRef, remote?: boolean): string {
  const { id, remote: elsewhere = remote } = typeof post === 'string' ? { id: post } : post;
  return `/api/${elsewhere ? 'remote-posts' : 'images'}/${segment(id)}`;
}

// The name given, else the one a File has.
function filename(image: ImageInput, fallback: string): string {
  return image.filename || (image.data as Partial<File>).name || fallback;
}

function toBlob(image: ImageInput): Blob {
  const data: FileData = image.data;
  // slice gives a Blob of the same content with another type.
  if (data instanceof Blob) return data.type || !image.type ? data : data.slice(0, data.size, image.type);
  const bytes = data instanceof Uint8Array ? data : new Uint8Array(data);
  return new Blob([bytes as Uint8Array<ArrayBuffer>], image.type ? { type: image.type } : {});
}
