import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createRequire } from 'node:module';
import { authorizationUrl, exchangeCode, LICENSES, Studiofed, StudiofedError } from '../../src/Studiofed.Client/dist/esm/index.js';
import { imageFromPath } from '../../src/Studiofed.Client/dist/esm/node.js';
import { fakeServer, json, noContent, post, route } from './fake-server.mjs';

const client = (server, options = {}) => new Studiofed({ server: 'https://photos.example', accessToken: 'sfa_token', fetch: server.fetch, ...options });

test('posts.create uploads every image with its alt text and options, and answers the post it gets back', async () => {
  const server = fakeServer([
    route('POST', '/api/images', () => json(post('p1'), 201)),
  ]);

  const created = await client(server).posts.create({
    images: [
      { data: new Uint8Array([1, 2, 3]), filename: 'a.jpg', type: 'image/jpeg', altText: 'First' },
      { data: new Blob([new Uint8Array([4])], { type: 'image/png' }), filename: 'b.png' },
    ],
    caption: 'Sunset #golden',
    visibility: 'unlisted',
    tags: ['sky', 'evening'],
    contentWarning: 'Bright',
    license: 'cc-by-nc',
  });

  assert.equal(created.id, 'p1');
  const form = server.requests[0].body;
  assert.ok(form instanceof FormData);
  assert.equal(server.requests[0].headers.get('authorization'), 'Bearer sfa_token');
  assert.equal(form.get('caption'), 'Sunset #golden');
  assert.deepEqual(form.getAll('files').map(f => [f.name, f.type, f.size]), [['a.jpg', 'image/jpeg', 3], ['b.png', 'image/png', 1]]);
  assert.deepEqual(form.getAll('altTexts'), ['First', '']);
  assert.deepEqual(form.getAll('tags'), ['sky', 'evening']);
  assert.equal(form.get('visibility'), 'unlisted');
  assert.equal(form.get('contentWarning'), 'Bright');
  assert.equal(form.get('license'), 'cc-by-nc');
  assert.equal(form.has('sensitive'), false);
});

// Regression: reading the post back needs the read scope, so a token with only write:posts failed after posting.
test('posts.create makes one request when the server answers the post', async () => {
  const server = fakeServer([
    route('POST', '/api/images', () => json(post('p1'), 201)),
    route('GET', '/api/images/p1', () => json({ error: 'insufficient_scope', scope: 'read' }, 403)),
  ]);

  const created = await client(server).posts.create({ images: [{ data: new Uint8Array([1]), filename: 'a.jpg' }] });

  assert.equal(created.id, 'p1');
  assert.equal(server.requests.length, 1);
});

test('posts.create reads the post back from an older server that answers only its id', async () => {
  const server = fakeServer([
    route('POST', '/api/images', () => json({ id: 'p1' }, 201)),
    route('GET', '/api/images/p1', () => json(post('p1'))),
  ]);

  const created = await client(server).posts.create({ images: [{ data: new Uint8Array([1]), filename: 'a.jpg' }] });

  assert.equal(created.caption, 'A caption');
  assert.deepEqual(server.requests.map(r => r.method), ['POST', 'GET']);
});

test('posts.create needs an image', async () => {
  await assert.rejects(client(fakeServer([])).posts.create({ images: [] }), TypeError);
});

test('posts.update, delete, list, byUser and likes use the right calls', async () => {
  const server = fakeServer([
    route('PATCH', '/api/images/p1', request => json({ ...post('p1'), ...JSON.parse(request.body) })),
    route('DELETE', '/api/images/p1', () => noContent()),
    route('GET', '/api/images', () => json([post('p1')])),
    route('GET', '/api/images/user/alice', () => json([])),
    route('POST', '/api/images/p1/like', () => json({ likeCount: 1, likedByMe: true })),
    route('DELETE', '/api/remote-posts/r1/like', () => json({ likeCount: 0, likedByMe: false })),
    route('POST', '/api/remote-posts/r1/boost', () => json({ boostCount: 1, boostedByMe: true })),
    route('DELETE', '/api/images/p1/boost', () => json({ boostCount: 0, boostedByMe: false })),
  ]);
  const api = client(server);

  const updated = await api.posts.update('p1', { license: 'cc0', media: [{ id: 'm1', altText: 'Better' }] });
  assert.equal(updated.license, 'cc0');
  assert.equal(await api.posts.delete('p1'), undefined);
  await api.posts.list({ limit: 5, tag: 'sky', before: new Date('2026-01-02T03:04:05Z') });
  await api.posts.byUser('alice', { boosts: true });
  assert.deepEqual(await api.posts.like('p1'), { likeCount: 1, likedByMe: true });
  assert.equal((await api.posts.unlike('r1', { remote: true })).likedByMe, false);
  assert.deepEqual(await api.posts.boost('r1', { remote: true }), { boostCount: 1, boostedByMe: true });
  assert.equal((await api.posts.unboost('p1')).boostedByMe, false);

  const list = server.requests[2].url;
  assert.equal(list.searchParams.get('limit'), '5');
  assert.equal(list.searchParams.get('tag'), 'sky');
  assert.equal(list.searchParams.get('before'), '2026-01-02T03:04:05.000Z');
  assert.equal(server.requests[3].url.searchParams.get('boosts'), 'true');
  assert.deepEqual(server.requests.map(r => `${r.method} ${r.path}`), [
    'PATCH /api/images/p1', 'DELETE /api/images/p1', 'GET /api/images', 'GET /api/images/user/alice', 'POST /api/images/p1/like', 'DELETE /api/remote-posts/r1/like',
    'POST /api/remote-posts/r1/boost', 'DELETE /api/images/p1/boost',
  ]);
});

test('likes, boosts and comments take a post from a timeline and know where it is from', async () => {
  const server = fakeServer([request => (request.path.startsWith('/api/') ? json({}) : undefined)]);
  const api = client(server);
  const here = { id: 'p1' };
  const elsewhere = { id: 'r1', remote: true };
  await api.posts.like(here);
  await api.posts.like(elsewhere);
  await api.posts.unlike(elsewhere);
  await api.posts.boost(elsewhere);
  await api.posts.unboost(here);
  await api.comments.list(elsewhere);
  await api.comments.add(elsewhere, 'Lovely');
  await api.posts.like({ id: 'r2' }, { remote: true });
  assert.deepEqual(server.requests.map(r => `${r.method} ${r.path}`), [
    'POST /api/images/p1/like', 'POST /api/remote-posts/r1/like', 'DELETE /api/remote-posts/r1/like', 'POST /api/remote-posts/r1/boost',
    'DELETE /api/images/p1/boost', 'GET /api/remote-posts/r1/comments', 'POST /api/remote-posts/r1/comments', 'POST /api/remote-posts/r2/like',
  ]);
});

test('uploads keep a File\'s name, and give a Blob without a type the one passed', async () => {
  const sent = [];
  const fetch = async (url, init) => { sent.push(...init.body.values()); return json(post('p1'), 201); };
  const bytes = new Uint8Array([1, 2, 3]);
  await client({ fetch }).posts.create({
    images: [
      { data: new File([bytes], 'sunset.jpg', { type: 'image/jpeg' }), type: 'image/png' },
      { data: new File([bytes], 'sunset.jpg'), filename: 'mine.png', type: 'image/png' },
      { data: new Blob([bytes]), type: 'image/webp' },
      { data: bytes, type: 'image/gif' },
    ],
  });
  const files = sent.filter(x => x instanceof Blob);
  assert.deepEqual(files.map(x => [x.name, x.type, x.size]), [
    ['sunset.jpg', 'image/jpeg', 3], ['mine.png', 'image/png', 3], ['image-3', 'image/webp', 3], ['image-4', 'image/gif', 3],
  ]);
});

const ids = async pages => {
  const all = [];
  for await (const posts of pages) all.push(posts.map(p => p.id));
  return all;
};

test('pages go on from where the server says, give each post once, and stop when it says no more', async () => {
  const next = (body, link) => new Response(JSON.stringify(body), { headers: link ? { Link: `<${link}>; rel="next"` } : {} });
  const server = fakeServer([
    route('GET', '/api/feed', request => (request.url.searchParams.get('before') === 'T1'
      ? next([post('b'), post('c')])
      : next([post('a'), post('b')], '/api/feed?limit=2&before=T1'))),
  ]);
  assert.deepEqual(await ids(client(server).timelines.homePages({ limit: 2 })), [['a', 'b'], ['c']]);
  assert.deepEqual(server.requests.map(r => r.url.search), ['?limit=2', '?limit=2&before=T1']);
  assert.ok(server.requests.every(r => r.headers.get('authorization') === 'Bearer sfa_token'));
});

test('a next page on another server is refused', async () => {
  const server = fakeServer([route('GET', '/api/feed', () => new Response(JSON.stringify([post('a')]), { headers: { Link: '<https://evil.example/api/feed>; rel="next"' } }))]);
  await assert.rejects(ids(client(server).timelines.homePages()), TypeError);
  assert.equal(server.requests.length, 1);
});

test('without the header, pages go on from when a post was boosted, or its place in an album', async () => {
  const feed = { '': [{ ...post('old'), createdUtc: 'T1', boostedUtc: 'T9' }], T9: [{ ...post('new'), createdUtc: 'T8', boostedUtc: null }], T8: [] };
  const album = { '': [{ ...post('x'), albumPosition: 0 }], 0: [{ ...post('y'), albumPosition: 4 }], 4: [] };
  const server = fakeServer([
    route('GET', '/api/images/user/alice', r => json(feed[r.url.searchParams.get('before') ?? ''])),
    route('GET', '/api/albums/a1/posts', r => json(album[r.url.searchParams.get('after') ?? ''])),
  ]);
  const api = client(server);
  assert.deepEqual(await ids(api.posts.byUserPages('alice', { boosts: true })), [['old'], ['new']]);
  assert.ok(server.requests.every(r => r.url.searchParams.get('boosts') === 'true'));
  assert.deepEqual(await ids(api.albums.postsPages('a1')), [['x'], ['y']]);
});

test('every list has pages, which take a signal', async () => {
  const server = fakeServer([request => (request.path.startsWith('/api/') ? json([]) : undefined)]);
  const api = client(server);
  const lists = [
    o => api.posts.listPages({ tag: 't', ...o }), o => api.posts.byUserPages('alice', o), o => api.albums.postsPages('a1', o),
    o => api.timelines.homePages(o), o => api.timelines.federatedPages({ tag: 't', ...o }),
  ];
  for (const list of lists) {
    assert.deepEqual(await ids(list({})), []);
    await assert.rejects(ids(list({ signal: AbortSignal.abort(new Error('closed')) })), /^Error: closed$/);
  }
  assert.deepEqual(server.requests.map(r => r.path + r.url.search), ['/api/images?tag=t', '/api/images/user/alice', '/api/albums/a1/posts', '/api/feed', '/api/timelines/federated?tag=t']);
  await assert.rejects(ids(api.albums.postsPages('..')), TypeError);
});

test('albums cover creating, filling, ordering and deleting', async () => {
  const server = fakeServer([
    route('POST', '/api/albums', request => json({ id: 'a1', ...JSON.parse(request.body) }, 201)),
    route('GET', '/api/albums/mine', request => json([{ id: 'a1', title: 'Trips', containsPost: request.url.searchParams.get('postId') === 'p1' }])),
    route('PUT', '/api/albums/a1', request => json({ id: 'a1', ...JSON.parse(request.body) })),
    route('POST', '/api/albums/a1/posts', () => noContent()),
    route('PUT', '/api/albums/a1/order', () => noContent()),
    route('GET', '/api/albums/a1/posts', () => json([post('p1')])),
    route('DELETE', '/api/albums/a1/posts/p1', () => noContent()),
    route('DELETE', '/api/albums/a1', () => noContent()),
  ]);
  const api = client(server);

  const album = await api.albums.create({ title: 'Trips' });
  assert.equal(album.kind, 'manual');
  assert.equal((await api.albums.mine({ postId: 'p1' }))[0].containsPost, true);
  await api.albums.update('a1', { title: 'Travels' });
  await api.albums.addPost('a1', 'p1');
  await api.albums.reorder('a1', ['p1']);
  await api.albums.posts('a1', { after: 3 });
  await api.albums.removePost('a1', 'p1');
  await api.albums.delete('a1');

  assert.deepEqual(JSON.parse(server.requests[3].body), { postId: 'p1' });
  assert.deepEqual(JSON.parse(server.requests[4].body), { postIds: ['p1'] });
  assert.equal(server.requests[5].url.searchParams.get('after'), '3');
});

test('comments, follows, timelines and profile', async () => {
  const server = fakeServer([
    route('POST', '/api/remote-posts/r1/comments', request => json({ id: 'c1', ...JSON.parse(request.body) })),
    route('GET', '/api/images/p1/comments', () => json([])),
    route('DELETE', '/api/comments/c1', () => noContent()),
    route('POST', '/api/follows', request => json({ ...JSON.parse(request.body), state: 'pending' })),
    route('DELETE', '/api/follows', request => json({ handle: request.url.searchParams.get('handle'), state: 'none' })),
    route('GET', '/api/follows/lookup', request => json({ handle: request.url.searchParams.get('q') })),
    route('GET', '/api/feed', () => json([])),
    route('GET', '/api/timelines/federated', () => json([])),
    route('PUT', '/api/profile', request => json({ user: JSON.parse(request.body) })),
  ]);
  const api = client(server);

  const comment = await api.comments.add('r1', 'Lovely', { remote: true, contentWarning: 'cw', visibility: 'private' });
  assert.deepEqual(comment, { id: 'c1', content: 'Lovely', contentWarning: 'cw', visibility: 'private' });
  await api.comments.list('p1');
  await api.comments.delete('c1');
  assert.equal((await api.follows.follow('@bob@elsewhere.example')).state, 'pending');
  assert.equal((await api.follows.unfollow('@bob@elsewhere.example')).state, 'none');
  assert.equal((await api.follows.lookup('@bob@elsewhere.example')).handle, '@bob@elsewhere.example');
  await api.timelines.home({ limit: 10 });
  await api.timelines.federated({ tag: 'sky' });
  assert.deepEqual(await api.profile.update({ defaultLicense: 'cc-by-sa' }), { defaultLicense: 'cc-by-sa' });
  assert.equal(server.requests[4].url.searchParams.get('handle'), '@bob@elsewhere.example');
});

test('profile.setAvatar, setHeader and removeHeader send the picture and answer the profile', async () => {
  const server = fakeServer([
    route('POST', '/api/profile/image', () => json({ user: { iconUrl: '/api/users/alice/avatar?v=1' } })),
    route('POST', '/api/profile/header', () => json({ user: { headerUrl: '/api/users/alice/header?v=1' } })),
    route('DELETE', '/api/profile/header', () => json({ user: { headerUrl: null } })),
  ]);
  const api = client(server);

  assert.deepEqual(await api.profile.setAvatar({ data: new Uint8Array([1, 2]), filename: 'me.png', type: 'image/png' }), { iconUrl: '/api/users/alice/avatar?v=1' });
  assert.deepEqual(await api.profile.setHeader({ data: new Blob([new Uint8Array([3])], { type: 'image/jpeg' }) }), { headerUrl: '/api/users/alice/header?v=1' });
  assert.deepEqual(await api.profile.removeHeader(), { headerUrl: null });

  const avatar = server.requests[0].body.get('file');
  assert.deepEqual([avatar.name, avatar.type, avatar.size], ['me.png', 'image/png', 2]);
  const header = server.requests[1].body.get('file');
  assert.deepEqual([header.name, header.type, header.size], ['header', 'image/jpeg', 1]);
  assert.equal(server.requests[2].method, 'DELETE');
});

test('an expired access token is refreshed first, once for concurrent requests, and handed to onTokens', async () => {
  const issued = [];
  let refreshes = 0;
  const server = fakeServer([
    route('POST', '/oauth/token', async request => {
      refreshes++;
      assert.equal(new URLSearchParams(request.body).get('refresh_token'), 'sfr_old');
      return json({ access_token: 'sfa_new', refresh_token: 'sfr_new', expires_in: 3600, scope: 'read' });
    }),
    route('GET', '/api/auth/me', request => json({ username: 'alice', token: request.headers.get('authorization') })),
  ]);
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid', expiresAt: Date.now() - 1, onTokens: t => issued.push(t) });

  const [first, second] = await Promise.all([api.me(), api.me()]);

  assert.equal(refreshes, 1);
  assert.equal(first.token, 'Bearer sfa_new');
  assert.equal(second.token, 'Bearer sfa_new');
  assert.equal(issued.length, 1);
  assert.equal(issued[0].refreshToken, 'sfr_new');
  assert.equal(api.tokens.accessToken, 'sfa_new');
});

test('a 401 triggers one refresh and a retry', async () => {
  const server = fakeServer([
    route('POST', '/oauth/token', () => json({ access_token: 'sfa_new', refresh_token: 'sfr_new', expires_in: 3600 })),
    route('GET', '/api/images/limits', request => request.headers.get('authorization') === 'Bearer sfa_new'
      ? json({ maxImagesPerPost: 10 })
      : json({ error: 'Authentication required.' }, 401)),
  ]);

  const limits = await client(server, { refreshToken: 'sfr_old', clientId: 'cid' }).limits();

  assert.equal(limits.maxImagesPerPost, 10);
  assert.equal(server.requests.length, 3);
});

// A server that gives out sfa_1, sfa_2 and so on, and accepts only the newest. /api/auth/me answers its first 401 when
// told to; /api/images/limits answers at once.
function renewingServer() {
  let newest = 0;
  let answerSlow;
  const slow = new Promise(resolve => { answerSlow = resolve; });
  const answer = request => request.headers.get('authorization') === `Bearer sfa_${newest}`
    ? json({ ok: true })
    : json({ error: 'Authentication required.' }, 401);
  const server = fakeServer([
    route('POST', '/oauth/token', () => {
      newest++;
      return json({ access_token: `sfa_${newest}`, refresh_token: `sfr_${newest}`, expires_in: 3600 });
    }),
    route('GET', '/api/images/limits', answer),
    route('GET', '/api/auth/me', async request => {
      if (request.headers.get('authorization') !== 'Bearer sfa_token') return answer(request);
      await slow;
      return json({ error: 'Authentication required.' }, 401);
    }),
  ]);
  return { ...server, answerSlow, renewals: () => newest };
}

test('a 401 that arrives after another request renewed the token retries with the new one', async () => {
  const server = renewingServer();
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid' });

  const slow = api.me();
  await api.limits();
  server.answerSlow();
  await slow;

  assert.equal(server.renewals(), 1);
  assert.equal(api.tokens.accessToken, 'sfa_1');
});

test('a 401 that arrives while new tokens are being stored waits for them, without renewing again', async () => {
  const server = renewingServer();
  let stored;
  let storing;
  const started = new Promise(resolve => { storing = resolve; });
  const onTokens = () => { storing(); return new Promise(resolve => { stored = resolve; }); };
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid', onTokens });

  const slow = api.me();
  const fast = api.limits();
  await started;
  server.answerSlow();
  await new Promise(resolve => setImmediate(resolve));
  assert.ok(!server.requests.some(x => x.headers.get('authorization') === 'Bearer sfa_1'));
  stored();
  await Promise.all([slow, fast]);

  assert.equal(server.renewals(), 1);
});

test('refresh() called directly shares a renewal that is running', async () => {
  const server = renewingServer();
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid' });

  await Promise.all([api.refresh(), api.refresh(), api.limits()]);

  assert.equal(server.renewals(), 1);
});

test('tokens that could not be stored are stored before the next request, without renewing again', async () => {
  const server = renewingServer();
  server.answerSlow();
  const full = new Error('disk full');
  const given = [];
  const onTokens = async tokens => { given.push(tokens); if (given.length === 1) throw full; };
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid', onTokens });

  await assert.rejects(api.me(), e => e instanceof StudiofedError && e.code === 'token_storage_failed' && e.cause === full);
  // Using the new token would have ended the old ones, which are all that's stored.
  assert.ok(!server.requests.some(x => x.headers.get('authorization') === 'Bearer sfa_1'));
  assert.equal(api.tokens.refreshToken, 'sfr_1');

  await Promise.all([api.me(), api.limits()]);

  assert.equal(server.renewals(), 1);
  assert.deepEqual(given.map(x => x.refreshToken), ['sfr_1', 'sfr_1']);
  await api.me();
  assert.equal(given.length, 2);
});

test('a request made while new tokens are being stored waits for them', async () => {
  const server = renewingServer();
  let stored;
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid', onTokens: () => new Promise(resolve => { stored = resolve; }) });

  const renewing = api.refresh();
  await new Promise(resolve => setTimeout(resolve, 5));
  const late = api.limits();
  await new Promise(resolve => setTimeout(resolve, 5));
  assert.equal(server.requests.length, 1);
  stored();
  await Promise.all([renewing, late]);
  assert.equal(server.renewals(), 1);
});

test('without a refresh token a 401 is an error, and insufficient_scope keeps its code', async () => {
  const server = fakeServer([
    route('GET', '/api/auth/me', () => json({ error: 'Authentication required.' }, 401)),
    route('DELETE', '/api/albums/a1', () => json({ error: 'insufficient_scope', scope: 'write:albums' }, 403)),
  ]);
  const api = client(server);

  await assert.rejects(api.me(), e => e instanceof StudiofedError && e.status === 401 && e.message === 'Authentication required.');
  await assert.rejects(api.albums.delete('a1'), e => e.status === 403 && e.code === 'insufficient_scope' && e.body.scope === 'write:albums');
  assert.equal(server.requests.length, 2);
});

test('an id that would change the path is refused before anything is sent', async () => {
  const server = fakeServer([]);
  const api = client(server);
  for (const id of ['', '.', '..', undefined]) {
    await assert.rejects(api.albums.removePost('a1', id), TypeError);
    await assert.rejects(api.albums.delete(id), TypeError);
    await assert.rejects(api.posts.get(id), TypeError);
    await assert.rejects(api.posts.byUser(id), TypeError);
    await assert.rejects(api.comments.add(id, 'Hello'), TypeError);
    await assert.rejects(api.comments.delete(id), TypeError);
  }
  assert.equal(server.requests.length, 0);

  // Anything else stays one part of the path.
  await assert.rejects(api.posts.get('../albums/a1?x#y'), StudiofedError);
  assert.equal(server.requests[0].path, '/api/images/..%2Falbums%2Fa1%3Fx%23y');
});

test('request() sends the token only to the client\'s own server', async () => {
  const server = fakeServer([route('GET', '/api/x', () => json({ ok: true }))]);
  const api = client(server);
  for (const address of ['https://other.example/x', '//other.example/x', 'http://photos.example/x', '\\\\other.example/x']) {
    await assert.rejects(api.request(address), TypeError);
  }
  assert.equal(server.requests.length, 0);
  assert.deepEqual(await api.request('https://photos.example/api/x'), { ok: true });
});

test('an http server needs allowInsecure, unless it is this computer', async () => {
  const options = { accessToken: 'sfa_token' };
  assert.throws(() => new Studiofed({ ...options, server: 'http://photos.example' }), TypeError);
  assert.throws(() => new Studiofed({ ...options, server: 'http://localhost.example' }), TypeError);
  assert.throws(() => new Studiofed({ ...options, server: 'ftp://localhost' }), TypeError);
  for (const server of ['http://localhost:5000', 'http://127.0.0.1:5000', 'http://[::1]:5000']) {
    assert.equal(new Studiofed({ ...options, server }).server, server);
  }
  assert.equal(new Studiofed({ ...options, server: 'http://nas.lan', allowInsecure: true }).server, 'http://nas.lan');

  const server = fakeServer([route('POST', '/oauth/token', () => json({ access_token: 'sfa_a' }))]);
  const exchange = { clientId: 'cid', redirectUri: 'app:/cb', code: 'c', fetch: server.fetch };
  await assert.rejects(exchangeCode('http://nas.lan', exchange), TypeError);
  assert.equal((await exchangeCode('http://nas.lan', { ...exchange, allowInsecure: true })).accessToken, 'sfa_a');
  assert.throws(() => authorizationUrl('http://nas.lan', { clientId: 'cid', redirectUri: 'app:/cb' }), TypeError);
});

test('server names are normalised and an access token is required', () => {
  assert.equal(new Studiofed({ server: 'photos.example/', accessToken: 'x' }).server, 'https://photos.example');
  assert.throws(() => new Studiofed({ server: 'photos.example', accessToken: '' }), TypeError);
});

test('LICENSES lists every code the server accepts', () => {
  assert.deepEqual(LICENSES.map(l => l.code), [
    'all-rights-reserved', 'public-domain', 'cc0', 'cc-by', 'cc-by-sa', 'cc-by-nc', 'cc-by-nc-sa', 'cc-by-nd', 'cc-by-nc-nd',
  ]);
  assert.ok(Object.isFrozen(LICENSES));
});

test('imageFromPath reads the file with its name and type', async () => {
  const dir = await mkdtemp(join(tmpdir(), 'studiofed-client-'));
  const path = join(dir, 'Sunset.JPG');
  await writeFile(path, new Uint8Array([9, 8, 7]));

  const image = await imageFromPath(path, { altText: 'A sunset' });

  assert.equal(image.filename, 'Sunset.JPG');
  assert.equal(image.type, 'image/jpeg');
  assert.equal(image.altText, 'A sunset');
  assert.deepEqual([...image.data], [9, 8, 7]);
});

test('the CommonJS build loads with require()', () => {
  const require = createRequire(import.meta.url);
  const cjs = require('../../src/Studiofed.Client/dist/cjs/index.js');
  assert.equal(typeof cjs.Studiofed, 'function');
  assert.equal(typeof require('../../src/Studiofed.Client/dist/cjs/node.js').imageFromPath, 'function');
});
