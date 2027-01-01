import { StudiofedError } from './errors.js';
import { exchange, parse, type Transport } from './http.js';
import type { Scope, Tokens } from './types.js';
import { normalise } from './urls.js';

/** For apps that can't receive a redirect, such as command-line tools: the person is shown a code to paste. */
export const OUT_OF_BAND = 'urn:ietf:wg:oauth:2.0:oob';


export interface RegisteredApp {
  id: string;
  name: string;
  website: string | null;
  scopes: Scope[];
  redirectUris: string[];
  clientId: string;
  /** Keep it secret. Not needed with PKCE, which public apps (browser, mobile, desktop, CLI) should use. */
  clientSecret: string;
}

export interface RegisterAppOptions extends Transport {
  name: string;
  /** Where people are sent back after approving. https, http://localhost or 127.0.0.1, an app's own scheme, or {@link OUT_OF_BAND}. */
  redirectUris: string[] | string;
  /** The most the app will ever ask for. Default `read`. */
  scopes?: Scope[];
  website?: string;
  /**
   * Whether the app can keep `clientSecret` secret, as one on a server can. If so it has to be sent to get, renew and
   * revoke tokens, so a leaked refresh token is no use without it. False for a browser, mobile, desktop or command-line
   * app, which should use PKCE. Left out, tokens need the secret only if their code was swapped with it and no PKCE.
   */
  confidential?: boolean;
}

/**
 * Registers an app with a server (POST /api/apps). No account or admin step is needed. Do it once and keep the
 * result. Its access tokens expire; the client renews them with the refresh token.
 */
export async function registerApp(server: string, options: RegisterAppOptions): Promise<RegisteredApp> {
  const request = {
    client_name: options.name,
    redirect_uris: Array.isArray(options.redirectUris) ? options.redirectUris : [options.redirectUris],
    scopes: (options.scopes ?? ['read']).join(' '),
    ...(options.confidential === undefined ? {} : { token_endpoint_auth_method: options.confidential ? 'client_secret_post' : 'none' }),
    ...(options.website ? { website: options.website } : {}),
  };
  let body: Record<string, any>;
  try {
    body = await postJson(server, '/api/apps', request, options);
  } catch (error) {
    // Older servers register apps only at Mastodon's address.
    if (!(error instanceof StudiofedError) || (error.status !== 404 && error.status !== 405)) throw error;
    body = await postJson(server, '/api/v1/apps', request, options);
  }
  return {
    id: body.id,
    name: body.name,
    website: body.website ?? null,
    scopes: body.scopes,
    redirectUris: body.redirect_uris,
    clientId: body.client_id,
    clientSecret: body.client_secret,
  };
}

export interface Pkce {
  /** Keep until the code comes back, then pass to {@link exchangeCode}. */
  verifier: string;
  challenge: string;
  method: 'S256';
}

/** A PKCE verifier and its challenge (RFC 7636), so an app can sign people in without a client secret. */
export async function createPkce(): Promise<Pkce> {
  const verifier = base64Url(globalThis.crypto.getRandomValues(new Uint8Array(32)));
  const digest = await globalThis.crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier));
  return { verifier, challenge: base64Url(new Uint8Array(digest)), method: 'S256' };
}

/** A random value for `state`, to check the redirect really answers this app's request. */
export function createState(): string {
  return base64Url(globalThis.crypto.getRandomValues(new Uint8Array(16)));
}

export interface AuthorizationUrlOptions {
  clientId: string;
  redirectUri: string;
  /** Within the app's registered scopes. Default `read`. */
  scopes?: Scope[];
  state?: string;
  /** From {@link createPkce}. Recommended for every app. */
  codeChallenge?: string;
  /** Allows an http:// server other than localhost, for a test or home network. */
  allowInsecure?: boolean;
}

/** Where to send the person to approve the app. They come back to `redirectUri` with `code` and `state`. */
export function authorizationUrl(server: string, options: AuthorizationUrlOptions): string {
  const url = new URL('/oauth/authorize', normalise(server, options.allowInsecure));
  url.searchParams.set('response_type', 'code');
  url.searchParams.set('client_id', options.clientId);
  url.searchParams.set('redirect_uri', options.redirectUri);
  url.searchParams.set('scope', (options.scopes ?? ['read']).join(' '));
  if (options.state) url.searchParams.set('state', options.state);
  if (options.codeChallenge) {
    url.searchParams.set('code_challenge', options.codeChallenge);
    url.searchParams.set('code_challenge_method', 'S256');
  }
  return url.toString();
}

export interface ExchangeCodeOptions extends Transport {
  clientId: string;
  redirectUri: string;
  code: string;
  /** With PKCE. */
  codeVerifier?: string;
  /** For confidential apps, with PKCE or without. */
  clientSecret?: string;
}

/** Swaps the code from the redirect for tokens. Each code works once, for 10 minutes. */
export async function exchangeCode(server: string, options: ExchangeCodeOptions): Promise<Tokens> {
  return tokensFrom(await postForm(server, '/oauth/token', {
    grant_type: 'authorization_code',
    client_id: options.clientId,
    redirect_uri: options.redirectUri,
    code: options.code,
    code_verifier: options.codeVerifier,
    client_secret: options.clientSecret,
  }, options));
}

export interface RefreshOptions extends Transport {
  clientId: string;
  refreshToken: string;
  clientSecret?: string;
  /** Fewer scopes than granted, if wanted. Never more. */
  scopes?: Scope[];
}

/** New tokens from a refresh token. Both change: keep the new refresh token, as the old one soon stops working. */
export async function refreshTokens(server: string, options: RefreshOptions): Promise<Tokens> {
  // A server needn't give a new refresh token (RFC 6749 §6): then the old one stays.
  return { refreshToken: options.refreshToken, ...tokensFrom(await postForm(server, '/oauth/token', {
    grant_type: 'refresh_token',
    client_id: options.clientId,
    refresh_token: options.refreshToken,
    client_secret: options.clientSecret,
    scope: options.scopes?.join(' '),
  }, options)) };
}

export interface RevokeOptions extends Transport {
  clientId: string;
  /** The access or refresh token. Revoking either ends both. */
  token: string;
  clientSecret?: string;
}

/** Signs the app out: the tokens stop working. */
export async function revokeToken(server: string, options: RevokeOptions): Promise<void> {
  await postForm(server, '/oauth/revoke', {
    client_id: options.clientId,
    token: options.token,
    client_secret: options.clientSecret,
  }, options);
}

// ---- helpers ----

function tokensFrom(body: Record<string, any>): Tokens {
  if (typeof body.access_token !== 'string' || !body.access_token) {
    throw new StudiofedError('The server answered without an access token.', 200, undefined, body);
  }
  return {
    accessToken: body.access_token,
    ...(body.refresh_token ? { refreshToken: body.refresh_token } : {}),
    ...(typeof body.expires_in === 'number' ? { expiresAt: Date.now() + body.expires_in * 1000 } : {}),
    ...(body.scope ? { scope: body.scope } : {}),
  };
}

function postJson(server: string, path: string, body: unknown, transport: Transport): Promise<Record<string, any>> {
  return post(server, path, 'application/json', JSON.stringify(body), transport);
}

function postForm(server: string, path: string, fields: Record<string, string | undefined>, transport: Transport): Promise<Record<string, any>> {
  const form = new URLSearchParams();
  for (const [key, value] of Object.entries(fields)) {
    if (value !== undefined && value !== '') form.set(key, value);
  }
  return post(server, path, 'application/x-www-form-urlencoded', form, transport);
}

async function post(server: string, path: string, type: string, body: BodyInit, transport: Transport): Promise<Record<string, any>> {
  const url = new URL(path, normalise(server, transport.allowInsecure));
  const answer = parse(await exchange(url, { method: 'POST', headers: { 'Content-Type': type, Accept: 'application/json' }, body }, transport));
  return typeof answer === 'object' && answer !== null ? answer : {};
}

function base64Url(bytes: Uint8Array): string {
  let binary = '';
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}
