import { getAuthBase } from '../contexts/AuthContext';

// The account's email address (/api/auth/email).
async function call(token, path, method, body) {
  const response = await fetch(`${getAuthBase()}/auth/email${path}`, {
    method,
    headers: {
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (response.status === 204) return null;
  const payload = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error(payload.error || payload.title || `Request failed (${response.status}).`);
  return payload;
}

// { email, pendingEmail }: the address, and the one waiting to be confirmed.
export const getEmail = token => call(token, '', 'GET');
// Answers { status }: 'confirm-email' (a link was sent to the new address) or 'changed' (the server sends no email).
export const changeEmail = (token, email, password, stepUp) => call(token, '', 'POST', { email, password, stepUp });
export const cancelEmailChange = token => call(token, '', 'DELETE');
export const confirmNewEmail = linkToken => call(null, '/confirm', 'POST', { token: linkToken });
