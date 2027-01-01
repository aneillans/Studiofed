import { request } from './request';

// Each album: id, username, title, description, kind ('manual' or 'tags'), tags, postCount (what the viewer can
// see), cover (a post, or null), isOwner, createdUtc, updatedUtc.
export const listAlbums = (token, username) => request(`/albums/user/${encodeURIComponent(username)}`, { token });
export const getAlbum = (token, id, signal) => request(`/albums/${id}`, { token, signal });
export const createAlbum = (token, album) => request('/albums', { method: 'POST', token, body: album });
export const updateAlbum = (token, id, album) => request(`/albums/${id}`, { method: 'PUT', token, body: album });
export const deleteAlbum = (token, id) => request(`/albums/${id}`, { method: 'DELETE', token });
export const addToAlbum = (token, id, postId) => request(`/albums/${id}/posts`, { method: 'POST', token, body: { postId } });
export const removeFromAlbum = (token, id, postId) => request(`/albums/${id}/posts/${postId}`, { method: 'DELETE', token });
export const reorderAlbum = (token, id, postIds) => request(`/albums/${id}/order`, { method: 'PUT', token, body: { postIds } });
// The signed-in account's hand-filled albums, each with containsPost.
export const albumsForPost = (token, postId) => request(`/albums/mine?postId=${postId}`, { token });

export const albumPath = album => `/@${album.username}/albums/${album.id}`;
export const albumPostsUrl = id => `/albums/${id}/posts`;
