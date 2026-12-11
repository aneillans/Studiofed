import { getAuthBase } from '../contexts/AuthContext';

// Likes a post (or removes the like) and resolves to { likeCount, likedByMe }. Posts kept from other servers go
// through /remote-posts, which also tells the author's server.
export async function setLiked(token, post, liked) {
  const path = post.remote ? `/remote-posts/${post.id}/like` : `/images/${post.id}/like`;
  const res = await fetch(`${getAuthBase()}${path}`, {
    method: liked ? 'POST' : 'DELETE',
    headers: { Authorization: `Bearer ${token}` },
  });
  if (!res.ok) throw new Error(`Could not save the appreciation (${res.status})`);
  return res.json();
}

// Who liked one of the caller's own posts, newest first, in the shape AccountCard shows.
export async function listLikers(token, postId) {
  const res = await fetch(`${getAuthBase()}/posts/${postId}/likes`, {
    headers: { Authorization: `Bearer ${token}` },
  });
  if (!res.ok) throw new Error(`Could not load who appreciated this (${res.status})`);
  return res.json();
}
