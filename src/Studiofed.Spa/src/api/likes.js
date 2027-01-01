import { request } from './request';

// Likes a post (or removes the like) and resolves to { likeCount, likedByMe }. Posts kept from other servers go
// through /remote-posts, which also tells the author's server.
export function setLiked(token, post, liked) {
  const path = post.remote ? `/remote-posts/${post.id}/like` : `/images/${post.id}/like`;
  return request(path, { method: liked ? 'POST' : 'DELETE', token });
}

// Who liked one of the caller's own posts, newest first, in the shape AccountCard shows.
export const listLikers = (token, postId) => request(`/posts/${postId}/likes`, { token });
