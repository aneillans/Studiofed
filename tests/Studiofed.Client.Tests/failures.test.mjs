import { test } from 'node:test';
import assert from 'node:assert/strict';
import { exchangeCode, refreshTokens, registerApp, revokeToken, Studiofed, StudiofedError } from '../../src/Studiofed.Client/dist/esm/index.js';
import { fakeServer, json, post, route } from './fake-server.mjs';

const client = (server, options = {}) => new Studiofed({ server: 'https://photos.example', accessToken: 'sfa_token', fetch: server.fetch, ...options });
const html = status => new Response('<h1>secret proxy page</h1>', { status, headers: { 'Content-Type': 'text/html' } });
// Accepts the connection and never answers.
const silent = () => new Promise(() => {});

test('a server that can\'t be reached is a StudiofedError with status 0 and the cause', async () => {
  const cause = new TypeError('fetch failed');
  const fetch = async () => { throw cause; };
  const calls = [
    client({ fetch }).me(),
    exchangeCode('photos.example', { clientId: 'cid', redirectUri: 'app:/cb', code: 'c', fetch }),
    registerApp('photos.example', { name: 'App', redirectUris: 'app:/cb', fetch }),
  ];
  for (const call of calls) {
    await assert.rejects(call, e => e instanceof StudiofedError && e.status === 0 && e.cause === cause);
  }
});

test('an answer cut off half way is a StudiofedError too', async () => {
  const fetch = async () => new Response(new ReadableStream({ start: c => c.error(new TypeError('terminated')) }));
  await assert.rejects(client({ fetch }).me(), e => e instanceof StudiofedError && e.status === 0 && e.cause.message === 'terminated');
});

test('a 200 that isn\'t JSON keeps its status, and the page stays out of the message', async () => {
  const server = fakeServer([route('GET', '/api/auth/me', () => html(200)), route('POST', '/oauth/token', () => html(200))]);
  const check = e => e instanceof StudiofedError && e.status === 200 && e.cause instanceof SyntaxError && !e.message.includes('secret');
  await assert.rejects(client(server).me(), check);
  await assert.rejects(refreshTokens('photos.example', { clientId: 'cid', refreshToken: 'sfr_old', fetch: server.fetch }), check);
});

test('an error page that isn\'t JSON gives the status', async () => {
  const server = fakeServer([route('GET', '/api/auth/me', () => html(502))]);
  await assert.rejects(client(server).me(), e => e.status === 502 && e.code === undefined && e.message.startsWith('Request failed (502'));
});

test('revokeToken takes an empty answer', async () => {
  const server = fakeServer([route('POST', '/oauth/revoke', () => new Response(null, { status: 200 }))]);
  await revokeToken('photos.example', { clientId: 'cid', token: 'sfa_a', fetch: server.fetch });
});

test('a renewal answered without an access token is refused, and the old tokens stay', async () => {
  const answers = [{}, { access_token: '' }, { access_token: null }, null, []];
  for (const answer of answers) {
    const server = fakeServer([
      route('POST', '/oauth/token', () => json(answer)),
      route('GET', '/api/auth/me', () => json({ error: 'Authentication required.' }, 401)),
    ]);
    const saved = [];
    const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid', onTokens: t => saved.push(t) });
    await assert.rejects(api.me(), StudiofedError);
    assert.deepEqual(api.tokens, { accessToken: 'sfa_token', refreshToken: 'sfr_old' });
    assert.equal(saved.length, 0);
  }
});

test('a renewal answered without a refresh token keeps the old one', async () => {
  const server = fakeServer([route('POST', '/oauth/token', () => json({ access_token: 'sfa_new' }))]);
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid' });
  await api.refresh();
  assert.deepEqual(api.tokens, { accessToken: 'sfa_new', refreshToken: 'sfr_old' });
});

test('code comes from the answer\'s code, then from error when that is one', async () => {
  const answers = [
    [{ error: 'Admins must set up two-factor sign-in first, in Settings.', code: 'two_factor_enrolment_required' }, 'two_factor_enrolment_required', 'Admins must set up two-factor sign-in first, in Settings.'],
    [{ error: 'insufficient_scope', scope: 'read' }, 'insufficient_scope', 'insufficient_scope'],
    [{ error: 'No account found for that handle.' }, undefined, 'No account found for that handle.'],
  ];
  for (const [body, code, message] of answers) {
    const server = fakeServer([route('GET', '/api/auth/me', () => json(body, 403))]);
    await assert.rejects(client(server).me(), e => e.status === 403 && e.code === code && e.message === message);
  }
});

test('retryAfter gives seconds from either form of the header', async () => {
  const later = new Date(Date.now() + 90_000).toUTCString();
  const answers = [['30', s => s === 30], [later, s => s > 80 && s <= 90], ['Thu, 01 Jan 2026 00:00:00 GMT', s => s === 0], ['soon', s => s === undefined], [undefined, s => s === undefined]];
  for (const [header, expected] of answers) {
    const server = fakeServer([route('GET', '/api/auth/me', () => new Response('', { status: 429, headers: header ? { 'Retry-After': header } : {} }))]);
    await assert.rejects(client(server).me(), e => e.status === 429 && expected(e.retryAfter), header);
  }
});

test('fetch is called on its own, as a browser\'s has to be', async () => {
  const server = fakeServer([route('GET', '/api/auth/me', () => json({ username: 'alice' })), route('POST', '/oauth/token', () => json({ access_token: 'sfa_new' }))]);
  async function fetch(...args) {
    if (this !== undefined && this !== globalThis) throw new TypeError("Failed to execute 'fetch' on 'Window': Illegal invocation");
    return server.fetch(...args);
  }
  const api = client({ fetch }, { refreshToken: 'sfr_old', clientId: 'cid' });
  assert.equal((await api.me()).username, 'alice');
  await api.refresh();
  await exchangeCode('photos.example', { clientId: 'cid', redirectUri: 'app:/cb', code: 'c', fetch });
});

test('every method takes a signal, and sends nothing once it is aborted', async () => {
  const server = fakeServer([]);
  const api = client(server);
  const options = { signal: AbortSignal.abort(new Error('closed')) };
  const image = { data: new Uint8Array([1]) };
  const { posts, albums, comments, follows, timelines, profile } = api;
  const calls = [
    () => api.request('/api/x', options), () => api.me(options), () => api.limits(options),
    () => posts.create({ images: [image] }, options), () => posts.get('p1', options), () => posts.update('p1', {}, options),
    () => posts.delete('p1', options), () => posts.list(options), () => posts.byUser('alice', options), () => posts.like('p1', options),
    () => posts.unlike('p1', options), () => posts.boost('p1', options), () => posts.unboost('p1', options),
    () => albums.mine(options), () => albums.byUser('alice', options), () => albums.get('a1', options), () => albums.posts('a1', options),
    () => albums.create({ title: 'A' }, options), () => albums.update('a1', {}, options), () => albums.delete('a1', options),
    () => albums.addPost('a1', 'p1', options), () => albums.removePost('a1', 'p1', options), () => albums.reorder('a1', [], options),
    () => comments.list('p1', options), () => comments.add('p1', 'Hi', options), () => comments.delete('c1', options),
    () => follows.list(options), () => follows.lookup('bob', options), () => follows.follow('bob', options), () => follows.unfollow('bob', options),
    () => timelines.home(options), () => timelines.federated(options),
    () => profile.get(options), () => profile.update({}, options), () => profile.setAvatar(image, options), () => profile.setHeader(image, options), () => profile.removeHeader(options),
  ];
  for (const call of calls) await assert.rejects(call, /^Error: closed$/, String(call));
  assert.equal(server.requests.length, 0);
});

test('aborting gives up on a request that is under way, with the signal\'s reason', async () => {
  const controller = new AbortController();
  const passed = [];
  const fetch = (url, init) => { passed.push(init.signal); return silent(); };
  const call = client({ fetch }).posts.create({ images: [{ data: new Uint8Array([1]) }] }, { signal: controller.signal });
  await new Promise(resolve => setImmediate(resolve));
  controller.abort();
  await assert.rejects(call, e => e.name === 'AbortError' && !(e instanceof StudiofedError));
  assert.ok(passed[0].aborted);
});

test('a server that never answers is given up on after the timeout, except for an upload', async () => {
  const api = client({ fetch: silent }, { timeout: 20 });
  const timedOut = e => e instanceof StudiofedError && e.status === 0 && e.code === 'timeout';
  await assert.rejects(api.me(), timedOut);
  await assert.rejects(client({ fetch: silent }).me({ timeout: 20 }), timedOut);
  await assert.rejects(api.posts.create({ images: [{ data: new Uint8Array([1]) }] }, { timeout: 20 }), timedOut);

  const controller = new AbortController();
  const upload = api.posts.create({ images: [{ data: new Uint8Array([1]) }] }, { signal: controller.signal });
  const first = await Promise.race([upload.catch(() => 'gave up'), new Promise(resolve => setTimeout(resolve, 60, 'still going'))]);
  assert.equal(first, 'still going');
  controller.abort();
  await assert.rejects(upload);
});

test('the timeout covers the body as well', async () => {
  const fetch = async () => new Response(new ReadableStream({}));
  await assert.rejects(client({ fetch }, { timeout: 20 }).me(), e => e.code === 'timeout');
});

test('giving up on one request leaves the renewal it was waiting for to the others', async () => {
  let renew;
  const server = fakeServer([
    route('POST', '/oauth/token', () => new Promise(resolve => { renew = () => resolve(json({ access_token: 'sfa_new', refresh_token: 'sfr_new' })); })),
    route('GET', '/api/auth/me', () => json({ username: 'alice' })),
    route('GET', '/api/images/p1', () => json(post('p1'))),
  ]);
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid', expiresAt: Date.now() - 1 });
  const controller = new AbortController();
  const dropped = api.posts.get('p1', { signal: controller.signal });
  const kept = api.me();
  await new Promise(resolve => setImmediate(resolve));
  controller.abort();
  await assert.rejects(dropped, e => e.name === 'AbortError');
  renew();
  assert.equal((await kept).username, 'alice');
  assert.equal(api.tokens.accessToken, 'sfa_new');
});

test('a renewal that is never answered lets go of everything waiting for it', async () => {
  let asked = 0;
  const server = fakeServer([
    route('POST', '/oauth/token', () => (++asked === 1 ? silent() : json({ access_token: 'sfa_new' }))),
    route('GET', '/api/auth/me', () => json({ username: 'alice' })),
  ]);
  const api = client(server, { refreshToken: 'sfr_old', clientId: 'cid', expiresAt: Date.now() - 1, timeout: 20 });
  for (const result of await Promise.allSettled([api.me(), api.me()])) assert.equal(result.reason.code, 'timeout');
  assert.equal((await api.me()).username, 'alice');
});
