import { useState } from 'react';
import { setLiked } from '../api/likes';

// A post's like count and the viewer's own like, starting from what the API sent with the post. toggle() updates
// straight away and settles on the server's answer, or goes back if the request fails.
export function useLike(post, token) {
  const [state, setState] = useState(() => fromPost(post));
  // The id of the post whose change is being saved.
  const [busy, setBusy] = useState(null);

  // Another post in the same component (stepping through a gallery), or the same one loaded again with a different
  // answer (for another viewer, say): start again from its numbers. While a change to it is being saved, the answer
  // is only kept, in case the change fails.
  const sent = fromPost(post);
  if (post && state.sent !== sent.sent) {
    setState(busy === post.id && state.id === post.id ? { ...state, sent: sent.sent, newer: sent } : sent);
  }

  async function toggle() {
    if (!token || !post || busy) return;
    const id = post.id;
    const next = !state.liked;
    const update = changes => setState(s => (s.id === id ? { ...s, ...changes } : s));
    setBusy(id);
    update({ liked: next, count: Math.max(0, state.count + (next ? 1 : -1)) });
    try {
      const result = await setLiked(token, post, next);
      update({ liked: result.likedByMe, count: result.likeCount, newer: undefined });
    } catch {
      setState(s => (s.id === id ? s.newer ?? { ...s, liked: state.liked, count: state.count } : s));
    } finally {
      setBusy(null);
    }
  }

  return { liked: state.liked, count: state.count, toggle };
}

function fromPost(post) {
  const liked = Boolean(post?.likedByMe);
  const count = post?.likeCount ?? 0;
  // sent: what the API's answer said, to tell when a newer one differs.
  return { id: post?.id, liked, count, sent: `${post?.id} ${liked} ${count}` };
}
