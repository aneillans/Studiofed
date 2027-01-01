// The built library against a real Studiofed server, whose address is in STUDIOFED_URL: `npm run test:api`. It makes an
// account of its own, so the server needs Registration__Mode=Open and Registration__RequireEmailConfirmation=false.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { crc32, deflateSync } from 'node:zlib';
import {
  authorizationUrl, createPkce, createState, exchangeCode, registerApp, revokeToken, Studiofed, StudiofedError,
} from '../../../src/Studiofed.Client/dist/esm/index.js';

const server = process.env.STUDIOFED_URL;
if (!server) throw new Error('Set STUDIOFED_URL to the address of a test server, such as http://localhost:18080.');

const redirectUri = 'http://127.0.0.1/callback';
const scopes = ['read', 'write:posts', 'write:comments', 'write:likes', 'write:boosts', 'write:albums', 'write:profile', 'write:follows'];
const username = `client${Date.now().toString(36)}`;
const saved = [];
let app;
let api;

// What the web app does, as the library leaves signing in and approving to it.
async function web(path, body, token) {
  const response = await fetch(new URL(path, server), {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) },
    body: JSON.stringify(body),
  });
  const text = await response.text();
  assert.ok(response.ok, `${path} answered ${response.status}: ${text}`);
  return text ? JSON.parse(text) : undefined;
}

// A plain square, in a colour of its own.
function png(...rgb) {
  const size = 32;
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type), data]);
    const out = Buffer.alloc(body.length + 8);
    out.writeUInt32BE(data.length, 0);
    body.copy(out, 4);
    out.writeUInt32BE(crc32(body), body.length + 4);
    return out;
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(size, 0);
  header.writeUInt32BE(size, 4);
  header.set([8, 2], 8);
  const row = Buffer.from([0, ...Array.from({ length: size }, () => rgb).flat()]);
  return new Uint8Array(Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk('IHDR', header), chunk('IDAT', deflateSync(Buffer.concat(Array(size).fill(row)))), chunk('IEND', Buffer.alloc(0)),
  ]));
}

const collect = async pages => {
  const all = [];
  for await (const posts of pages) all.push(...posts.map(p => p.id));
  return all;
};

before(async () => {
  const password = 'a long test password';
  await web('/api/auth/register', { username, email: `${username}@example.com`, password, agreement: true });
  const { token } = await web('/api/auth/login', { usernameOrEmail: username, password });

  app = await registerApp(server, { name: 'Client tests', redirectUris: redirectUri, scopes });
  const pkce = await createPkce();
  const state = createState();
  const asked = new URL(authorizationUrl(server, { clientId: app.clientId, redirectUri, scopes, state, codeChallenge: pkce.challenge }));
  const { redirectTo } = await web('/api/oauth/authorize', { ...Object.fromEntries(asked.searchParams), approve: true }, token);
  const answer = new URL(redirectTo).searchParams;
  assert.equal(answer.get('state'), state);

  const tokens = await exchangeCode(server, { clientId: app.clientId, redirectUri, code: answer.get('code'), codeVerifier: pkce.verifier });
  api = new Studiofed({ server, clientId: app.clientId, ...tokens, onTokens: t => { saved.push(t); } });
});

after(async () => {
  if (!api) return;
  await revokeToken(server, { clientId: app.clientId, token: api.tokens.accessToken });
  await assert.rejects(new Studiofed({ server, accessToken: api.tokens.accessToken }).me(), e => e instanceof StudiofedError && e.status === 401 && e.code === 'unauthenticated');
});

test('the token is for the account that approved', async () => {
  assert.equal((await api.me()).username, username);
  assert.ok((await api.limits()).maxImagesPerPost > 0);
});

test('renewing gives tokens that work', async () => {
  await api.refresh();
  assert.equal(saved.length, 1);
  assert.equal(api.tokens.accessToken, saved[0].accessToken);
  assert.equal((await api.me()).username, username);
});

test('a post: made, changed, liked, boosted, commented on and deleted', async () => {
  const post = await api.posts.create({
    images: [{ data: new File([png(200, 40, 40)], 'red.png'), altText: 'A red square' }, { data: png(40, 200, 40), type: 'image/png' }],
    caption: 'Two squares #clienttest',
    license: 'cc-by',
  });
  assert.equal(post.visibility, 'Public');
  assert.equal(post.media.length, 2);
  assert.equal(post.media[0].altText, 'A red square');
  assert.deepEqual(post.tags, ['clienttest']);

  const changed = await api.posts.update(post.id, { caption: '', visibility: 'followers', tags: [] });
  assert.equal(changed.caption, '');
  assert.equal(changed.visibility, 'FollowersOnly');
  await api.posts.update(post.id, { visibility: 'public' });

  assert.equal((await api.posts.like(post)).likedByMe, true);
  assert.equal((await api.posts.unlike(post)).likedByMe, false);
  await api.posts.boost(post);
  assert.equal((await api.posts.get(post.id)).boostedByMe, true);
  await api.posts.unboost(post);

  const comment = await api.comments.add(post, 'Nice square');
  assert.deepEqual((await api.comments.list(post)).map(c => c.id), [comment.id]);
  await api.comments.delete(comment.id);
  assert.deepEqual(await api.comments.list(post), []);

  await api.posts.delete(post.id);
  await assert.rejects(api.posts.get(post.id), e => e instanceof StudiofedError && e.status === 404 && e.code === 'not_found');
});

test('an album, and lists walked a page at a time', async () => {
  const posts = [];
  for (let i = 0; i < 3; i++) posts.push((await api.posts.create({ images: [{ data: png(i * 60, 0, 90), type: 'image/png' }] })).id);
  const newest = posts.toReversed();
  assert.deepEqual(await collect(api.posts.byUserPages(username, { limit: 1 })), newest);
  assert.deepEqual(await collect(api.timelines.homePages({ limit: 2 })), newest);

  // The oldest, boosted now, comes first. The others follow it.
  await api.posts.boost(posts[0]);
  const boosted = [posts[0], posts[2], posts[1]];
  assert.deepEqual(await collect(api.timelines.homePages({ limit: 1 })), boosted);
  assert.deepEqual(await collect(api.posts.byUserPages(username, { limit: 1, boosts: true })), boosted);

  const album = await api.albums.create({ title: 'Squares' });
  for (const id of posts) await api.albums.addPost(album.id, id);
  const order = [posts[1], posts[2], posts[0]];
  await api.albums.reorder(album.id, order);
  assert.deepEqual(await collect(api.albums.postsPages(album.id, { limit: 2 })), order);
  await api.albums.delete(album.id);
  for (const id of posts) await api.posts.delete(id);
  assert.deepEqual(await api.posts.byUser(username), []);
});

test('the profile', async () => {
  const profile = await api.profile.update({ displayName: 'Client Tests', watermarkPosition: 'bottom-left' });
  assert.equal(profile.displayName, 'Client Tests');
  assert.equal((await api.profile.setAvatar({ data: png(1, 2, 3), type: 'image/png' })).displayName, 'Client Tests');
  assert.equal((await api.profile.get()).watermarkPosition, 'bottom-left');
});

test('errors keep the server\'s status, code and words', async () => {
  const readOnly = new Studiofed({ server, accessToken: 'sfa_wrong' });
  await assert.rejects(readOnly.me(), e => e instanceof StudiofedError && e.status === 401);
  await assert.rejects(api.posts.create({ images: [{ data: new Uint8Array([1, 2, 3]) }] }), e => e.status === 400 && e.message.length > 0);
});
