import { useState } from 'react';
import { setLiked } from '../api/likes';

// A post's like count and the viewer's own like, starting from what the API sent with the post. toggle() updates
// straight away and settles on the server's answer, or goes back if the request fails.
export function useLike(post, token) {
  const [state, setState] = useState(() => fromPost(post));
  const [busy, setBusy] = useState(false);

  // Another post in the same component (stepping through a gallery): start again from its numbers.
  if (post && state.id !== post.id) {
    setState(fromPost(post));
  }

  async function toggle() {
    if (!token || !post || busy) return;
    const id = post.id;
    const next = !state.liked;
    const update = changes => setState(s => (s.id === id ? { ...s, ...changes } : s));
    setBusy(true);
    update({ liked: next, count: Math.max(0, state.count + (next ? 1 : -1)) });
    try {
      const result = await setLiked(token, post, next);
      update({ liked: result.likedByMe, count: result.likeCount });
    } catch {
      update({ liked: state.liked, count: state.count });
    } finally {
      setBusy(false);
    }
  }

  return { liked: state.liked, count: state.count, toggle };
}

function fromPost(post) {
  return { id: post?.id, liked: Boolean(post?.likedByMe), count: post?.likeCount ?? 0 };
}
