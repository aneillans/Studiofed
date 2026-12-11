import { getAuthBase } from '../contexts/AuthContext';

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
  if (!res.ok) throw new Error(payload.error || payload.detail || `Request failed (${res.status})`);
  return payload;
}

const json = (method, body) => ({ method, body: JSON.stringify(body) });

// Each album: id, username, title, description, kind ('manual' or 'tags'), tags, postCount (what the viewer can
// see), cover (a post, or null), isOwner, createdUtc, updatedUtc.
export const listAlbums = (token, username) => call(token, `/albums/user/${encodeURIComponent(username)}`);
export const getAlbum = (token, id) => call(token, `/albums/${id}`);
export const createAlbum = (token, album) => call(token, '/albums', json('POST', album));
export const updateAlbum = (token, id, album) => call(token, `/albums/${id}`, json('PUT', album));
export const deleteAlbum = (token, id) => call(token, `/albums/${id}`, { method: 'DELETE' });
export const addToAlbum = (token, id, postId) => call(token, `/albums/${id}/posts`, json('POST', { postId }));
export const removeFromAlbum = (token, id, postId) => call(token, `/albums/${id}/posts/${postId}`, { method: 'DELETE' });
export const reorderAlbum = (token, id, postIds) => call(token, `/albums/${id}/order`, json('PUT', { postIds }));
// The signed-in account's hand-filled albums, each with containsPost.
export const albumsForPost = (token, postId) => call(token, `/albums/mine?postId=${postId}`);

export const albumPath = album => `/@${album.username}/albums/${album.id}`;
export const albumPostsUrl = id => `${getAuthBase()}/albums/${id}/posts`;
