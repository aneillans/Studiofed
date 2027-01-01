import { request } from './request';

// Posts kept from other servers have their comments under /remote-posts; adding one there also sends it to the
// author's server.
function commentsPath(post) {
  return post.remote ? `/remote-posts/${post.id}/comments` : `/images/${post.id}/comments`;
}

// Oldest first, only those the viewer can read; each with the author (kind, handle, username, displayName,
// avatarUrl, profileUrl), content, contentWarning (null for none), visibility, createdUtc and canDelete.
export const listComments = (token, post) => request(commentsPath(post), { token });
// visibility: public, unlisted, followers or private; empty for the post's own, which it's never wider than.
export const addComment = (token, post, content, contentWarning = '', visibility = '') =>
  request(commentsPath(post), {
    method: 'POST',
    token,
    body: { content, contentWarning: contentWarning || null, visibility: visibility || null },
  });
export const deleteComment = (token, id) => request(`/comments/${id}`, { method: 'DELETE', token });
