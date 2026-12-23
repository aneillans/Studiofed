import { getAuthBase } from '../contexts/AuthContext';

// Posts kept from other servers have their comments under /remote-posts; adding one there also sends it to the
// author's server.
function commentsPath(post) {
  return post.remote ? `/remote-posts/${post.id}/comments` : `/images/${post.id}/comments`;
}

async function call(token, path, options = {}) {
  const res = await fetch(`${getAuthBase()}${path}`, {
    ...options,
    headers: {
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(options.body ? { 'Content-Type': 'application/json' } : {}),
    },
  });
  if (res.status === 204) return null;
  const payload = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(payload.detail || payload.error || `Request failed (${res.status})`);
  return payload;
}

// Oldest first, only those the viewer can read; each with the author (kind, handle, username, displayName,
// avatarUrl, profileUrl), content, contentWarning (null for none), visibility, createdUtc and canDelete.
export const listComments = (token, post) => call(token, commentsPath(post));
// visibility: public, unlisted, followers or private; empty for the post's own, which it's never wider than.
export const addComment = (token, post, content, contentWarning = '', visibility = '') =>
  call(token, commentsPath(post), {
    method: 'POST',
    body: JSON.stringify({ content, contentWarning: contentWarning || null, visibility: visibility || null }),
  });
export const deleteComment = (token, id) => call(token, `/comments/${id}`, { method: 'DELETE' });
