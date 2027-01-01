import { request } from './request';

// Authorised apps and personal tokens (/api/settings), and the OAuth consent page (/api/oauth/authorize).
export const listAuthorisedApps = token => request('/settings/apps', { token });
export const revokeApp = (token, id) => request(`/settings/apps/${id}`, { method: 'DELETE', token });
export const listPersonalTokens = token => request('/settings/tokens', { token });
export const createPersonalToken = (token, name, scopes) => request('/settings/tokens', { method: 'POST', token, body: { name, scopes } });
export const revokePersonalToken = (token, id) => request(`/settings/tokens/${id}`, { method: 'DELETE', token });

// The authorization request's own query string (client_id, redirect_uri, scope, state, code_challenge…) is passed
// through untouched.
export const describeAuthorization = search => request(`/oauth/authorize${search}`);
export const decideAuthorization = (token, params, approve) => request('/oauth/authorize', {
  method: 'POST',
  token,
  body: { ...params, approve },
});
