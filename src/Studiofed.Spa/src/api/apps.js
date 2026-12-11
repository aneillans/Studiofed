import { getAuthBase } from '../contexts/AuthContext';

// Authorised apps and personal tokens (/api/settings), and the OAuth consent page (/api/oauth/authorize).
async function call(token, path, options = {}) {
  const response = await fetch(`${getAuthBase()}${path}`, {
    ...options,
    headers: {
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(options.body ? { 'Content-Type': 'application/json' } : {}),
    },
  });
  if (response.status === 204) return null;
  const payload = await response.json().catch(() => ({}));
  if (!response.ok) {
    const error = new Error(payload.error_description || payload.error || `Request failed (${response.status}).`);
    error.code = payload.error;
    throw error;
  }
  return payload;
}

export const listAuthorisedApps = token => call(token, '/settings/apps');
export const revokeApp = (token, id) => call(token, `/settings/apps/${id}`, { method: 'DELETE' });
export const listPersonalTokens = token => call(token, '/settings/tokens');
export const createPersonalToken = (token, name, scopes) => call(token, '/settings/tokens', { method: 'POST', body: JSON.stringify({ name, scopes }) });
export const revokePersonalToken = (token, id) => call(token, `/settings/tokens/${id}`, { method: 'DELETE' });

// The authorization request's own query string (client_id, redirect_uri, scope, state, code_challenge…) is passed
// through untouched.
export const describeAuthorization = search => call(null, `/oauth/authorize${search}`);
export const decideAuthorization = (token, params, approve) => call(token, '/oauth/authorize', {
  method: 'POST',
  body: JSON.stringify({ ...params, approve }),
});
