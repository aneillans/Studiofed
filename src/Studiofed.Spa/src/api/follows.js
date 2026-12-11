import { getAuthBase } from '../contexts/AuthContext';

// Calls to /api/follows. Each resolves to the JSON body or throws an Error carrying the server's message.
async function call(token, path, options = {}) {
  const response = await fetch(`${getAuthBase()}/follows${path}`, {
    ...options,
    headers: {
      Authorization: `Bearer ${token}`,
      ...(options.body ? { 'Content-Type': 'application/json' } : {}),
      ...options.headers,
    },
  });
  const payload = await response.json().catch(() => ({}));
  if (!response.ok) {
    throw new Error(payload.error || payload.detail || (response.status === 404 ? 'No account found for that handle.' : `Request failed (${response.status}).`));
  }
  return payload;
}

export const listFollowing = token => call(token, '');
export const lookupAccount = (token, query) => call(token, `/lookup?q=${encodeURIComponent(query)}`);
export const followAccount = (token, handle) => call(token, '', { method: 'POST', body: JSON.stringify({ handle }) });
export const unfollowAccount = (token, handle) => call(token, `?handle=${encodeURIComponent(handle)}`, { method: 'DELETE' });
