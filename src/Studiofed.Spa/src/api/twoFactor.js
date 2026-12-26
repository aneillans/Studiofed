import { getAuthBase } from '../contexts/AuthContext';

// Two-factor sign-in (/api/auth/two-factor and the sign-in steps under /api/auth), and the WebAuthn calls passkeys need.
async function call(token, path, body) {
  const response = await fetch(`${getAuthBase()}${path}`, {
    method: body === undefined ? 'GET' : 'POST',
    headers: {
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (response.status === 204) return null;
  const payload = await response.json().catch(() => ({}));
  if (!response.ok) {
    const error = new Error(payload.error || payload.title || `Request failed (${response.status}).`);
    error.code = payload.code;
    throw error;
  }
  return payload;
}

export const getTwoFactor = token => call(token, '/auth/two-factor');
// Changing two-factor settings needs the password and, with two-factor on, a second factor again (stepUp below).
export const beginTotp = (token, password, stepUp) => call(token, '/auth/two-factor/totp', { password, stepUp });
export const confirmTotp = (token, code) => call(token, '/auth/two-factor/totp/confirm', { code });
export const disableTotp = (token, password, stepUp) => call(token, '/auth/two-factor/totp/disable', { password, stepUp });
export const newRecoveryCodes = (token, password, stepUp) => call(token, '/auth/two-factor/recovery-codes', { password, stepUp });
export const removePasskey = (token, id, password, stepUp) => call(token, `/auth/two-factor/passkeys/${id}/delete`, { password, stepUp });

// A step-up prompt for the signed-in account: { challenge, methods, passkeyOptions }. methods is empty when
// two-factor is off, and then the password alone is asked for.
export const beginStepUp = token => call(token, '/auth/two-factor/step-up', {});

// Answers a step-up prompt with a code (app or recovery) or, with usePasskey, this device's passkey. Undefined when the
// prompt needs no answer.
export async function answerStepUp(prompt, { code, usePasskey }) {
  if (!prompt?.methods?.length) return undefined;
  if (usePasskey) {
    const credential = await navigator.credentials.get({ publicKey: requestOptions(prompt.passkeyOptions) });
    return { challenge: prompt.challenge, credential: credentialJson(credential) };
  }
  return { challenge: prompt.challenge, code };
}

// Registers a passkey on this device: the server's options, the browser's prompt, then the server keeps the key. A
// passkey signs in by itself, so the password (and stepUp, with two-factor on) go with it.
export async function addPasskey(token, name, password, stepUp) {
  const { challenge, options } = await call(token, '/auth/two-factor/passkeys/options', {});
  const credential = await navigator.credentials.create({ publicKey: creationOptions(options) });
  return call(token, '/auth/two-factor/passkeys', { challenge, name, credential: credentialJson(credential), password, stepUp });
}

// Finishes a password sign-in with a code (app or recovery) or the passkey for the challenge's options.
export async function finishSecondFactor(challenge, { code, passkeyOptions }) {
  const credential = passkeyOptions
    ? credentialJson(await navigator.credentials.get({ publicKey: requestOptions(passkeyOptions) }))
    : undefined;
  return call(null, '/auth/login/second-factor', { challenge, code, credential });
}

// Signs in with a passkey alone; the browser asks which one.
export async function passkeySignIn() {
  const { challenge, options } = await call(null, '/auth/passkey/options', {});
  const credential = await navigator.credentials.get({ publicKey: requestOptions(options) });
  return call(null, '/auth/passkey', { challenge, credential: credentialJson(credential) });
}

export const passkeysSupported = () => typeof window !== 'undefined' && Boolean(window.PublicKeyCredential);

// ---- WebAuthn JSON: the server sends and takes base64url where the browser wants ArrayBuffers ----

function fromBase64Url(text) {
  const base64 = text.replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(text.length / 4) * 4, '=');
  return Uint8Array.from(atob(base64), c => c.charCodeAt(0)).buffer;
}

function toBase64Url(buffer) {
  let text = '';
  for (const byte of new Uint8Array(buffer)) text += String.fromCharCode(byte);
  return btoa(text).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

// Null members (which the server sends for unset options) are left out: the browser rejects some of them.
function withoutNulls(value) {
  return Object.fromEntries(Object.entries(value).filter(([, v]) => v !== null && v !== undefined));
}

function descriptors(list) {
  return (list || []).map(d => withoutNulls({ ...d, id: fromBase64Url(d.id) }));
}

function creationOptions(options) {
  return withoutNulls({
    ...options,
    challenge: fromBase64Url(options.challenge),
    user: { ...options.user, id: fromBase64Url(options.user.id) },
    excludeCredentials: descriptors(options.excludeCredentials),
    authenticatorSelection: options.authenticatorSelection ? withoutNulls(options.authenticatorSelection) : undefined,
    extensions: options.extensions ? withoutNulls(options.extensions) : undefined,
  });
}

function requestOptions(options) {
  return withoutNulls({
    ...options,
    challenge: fromBase64Url(options.challenge),
    allowCredentials: descriptors(options.allowCredentials),
    extensions: options.extensions ? withoutNulls(options.extensions) : undefined,
  });
}

function credentialJson(credential) {
  if (typeof credential.toJSON === 'function') return credential.toJSON();
  const r = credential.response;
  const response = r.attestationObject
    ? { attestationObject: toBase64Url(r.attestationObject), clientDataJSON: toBase64Url(r.clientDataJSON), transports: r.getTransports?.() || [] }
    : {
        authenticatorData: toBase64Url(r.authenticatorData),
        clientDataJSON: toBase64Url(r.clientDataJSON),
        signature: toBase64Url(r.signature),
        userHandle: r.userHandle ? toBase64Url(r.userHandle) : null,
      };
  return { id: credential.id, rawId: toBase64Url(credential.rawId), type: credential.type, response, clientExtensionResults: credential.getClientExtensionResults() };
}
