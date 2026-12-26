import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import {
  authorizationUrl, createPkce, createState, exchangeCode, OUT_OF_BAND, refreshTokens, registerApp, revokeToken, StudiofedError,
} from '../../src/Studiofed.Client/dist/esm/index.js';
import { fakeServer, json, route } from './fake-server.mjs';

test('registerApp falls back to Mastodon\'s address on an older server', async () => {
  const server = fakeServer([route('POST', '/api/v1/apps', () => json({ id: '1', name: 'Old', scopes: ['read'], redirect_uris: ['urn:ietf:wg:oauth:2.0:oob'], client_id: 'cid', client_secret: 'secret' }))]);

  const app = await registerApp('photos.example', { name: 'Old', redirectUris: 'urn:ietf:wg:oauth:2.0:oob', fetch: server.fetch });

  assert.equal(app.clientId, 'cid');
  assert.deepEqual(server.requests.map(r => r.url.pathname), ['/api/apps', '/api/v1/apps']);
});

test('registerApp sends Mastodon-shaped JSON and returns camelCase', async () => {
  const server = fakeServer([route('POST', '/api/apps', () => json({
    id: '1', name: 'Uploader', website: null, scopes: ['read', 'write:posts'],
    redirect_uri: 'http://localhost:8765/cb', redirect_uris: ['http://localhost:8765/cb'], client_id: 'cid', client_secret: 'secret',
  }))]);

  const app = await registerApp('photos.example', { name: 'Uploader', redirectUris: 'http://localhost:8765/cb', scopes: ['read', 'write:posts'], fetch: server.fetch });

  assert.equal(app.clientId, 'cid');
  assert.equal(app.clientSecret, 'secret');
  assert.deepEqual(app.redirectUris, ['http://localhost:8765/cb']);
  const sent = server.requests[0];
  assert.equal(sent.url.origin, 'https://photos.example');
  assert.deepEqual(JSON.parse(sent.body), { client_name: 'Uploader', redirect_uris: ['http://localhost:8765/cb'], scopes: 'read write:posts' });
});

test('registerApp says when an app can keep its secret', async () => {
  const server = fakeServer([route('POST', '/api/apps', () => json({ id: '1', name: 'Bot', scopes: ['read'], redirect_uris: ['urn:ietf:wg:oauth:2.0:oob'], client_id: 'cid', client_secret: 'secret' }))]);

  for (const confidential of [true, false]) {
    await registerApp('photos.example', { name: 'Bot', redirectUris: OUT_OF_BAND, confidential, fetch: server.fetch });
  }

  assert.deepEqual(server.requests.map(r => JSON.parse(r.body).token_endpoint_auth_method), ['client_secret_post', 'none']);
});

test('createPkce makes an S256 challenge of its verifier', async () => {
  const pkce = await createPkce();
  assert.match(pkce.verifier, /^[A-Za-z0-9_-]{43}$/);
  assert.equal(pkce.challenge, createHash('sha256').update(pkce.verifier).digest('base64url'));
  assert.notEqual(createState(), createState());
});

test('authorizationUrl points at the consent page with every parameter', () => {
  const url = new URL(authorizationUrl('https://photos.example/some/path', {
    clientId: 'cid', redirectUri: OUT_OF_BAND, scopes: ['read', 'write:albums'], state: 's', codeChallenge: 'c',
  }));
  assert.equal(url.origin + url.pathname, 'https://photos.example/oauth/authorize');
  assert.equal(url.searchParams.get('response_type'), 'code');
  assert.equal(url.searchParams.get('scope'), 'read write:albums');
  assert.equal(url.searchParams.get('redirect_uri'), OUT_OF_BAND);
  assert.equal(url.searchParams.get('code_challenge_method'), 'S256');
});

test('exchangeCode posts a form and works out when the token expires', async () => {
  const server = fakeServer([route('POST', '/oauth/token', () => json({
    access_token: 'sfa_a', token_type: 'Bearer', scope: 'read', created_at: 1, expires_in: 3600, refresh_token: 'sfr_r',
  }))]);
  const before = Date.now();

  const tokens = await exchangeCode('https://photos.example', { clientId: 'cid', redirectUri: OUT_OF_BAND, code: 'code', codeVerifier: 'v', fetch: server.fetch });

  assert.equal(tokens.accessToken, 'sfa_a');
  assert.equal(tokens.refreshToken, 'sfr_r');
  assert.ok(tokens.expiresAt >= before + 3600_000);
  const form = new URLSearchParams(server.requests[0].body);
  assert.equal(form.get('grant_type'), 'authorization_code');
  assert.equal(form.get('code_verifier'), 'v');
  assert.equal(form.has('client_secret'), false);
});

test('OAuth errors become StudiofedError with the code', async () => {
  const server = fakeServer([route('POST', '/oauth/token', () => json({ error: 'invalid_grant', error_description: 'The code is used.' }, 400))]);

  await assert.rejects(
    refreshTokens('https://photos.example', { clientId: 'cid', refreshToken: 'old', fetch: server.fetch }),
    error => error instanceof StudiofedError && error.status === 400 && error.code === 'invalid_grant' && error.message === 'The code is used.',
  );
});

test('revokeToken posts the token', async () => {
  const server = fakeServer([route('POST', '/oauth/revoke', () => json({}))]);
  await revokeToken('https://photos.example', { clientId: 'cid', token: 'sfa_a', fetch: server.fetch });
  assert.equal(new URLSearchParams(server.requests[0].body).get('token'), 'sfa_a');
});
