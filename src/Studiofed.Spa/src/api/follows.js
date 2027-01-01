import { request } from './request';

// Calls to /api/follows, each resolving to the JSON body.
export const listFollowing = token => request('/follows', { token });
export const followAccount = (token, handle) => request('/follows', { method: 'POST', token, body: { handle } });
export const unfollowAccount = (token, handle) => request(`/follows?handle=${encodeURIComponent(handle)}`, { method: 'DELETE', token });

export async function lookupAccount(token, query) {
  try {
    return await request(`/follows/lookup?q=${encodeURIComponent(query)}`, { token });
  } catch (err) {
    // The answer has no words of its own when there's no such account.
    if (err.status === 404 && !err.payload?.error && !err.payload?.detail) err.message = 'No account found for that handle.';
    throw err;
  }
}
