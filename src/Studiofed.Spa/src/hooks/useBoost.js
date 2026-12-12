import { useState } from 'react';
import { setBoosted } from '../api/boosts';

// A post's boost count and the viewer's own boost, starting from what the API sent with the post. toggle() updates
// straight away and settles on the server's answer, or goes back if the request fails.
export function useBoost(post, token) {
  const [state, setState] = useState(() => fromPost(post));
  const [busy, setBusy] = useState(false);

  // Another post in the same component (stepping through a gallery): start again from its numbers.
  if (post && state.id !== post.id) {
    setState(fromPost(post));
  }

  async function toggle() {
    if (!token || !post || busy) return;
    const id = post.id;
    const next = !state.boosted;
    const update = changes => setState(s => (s.id === id ? { ...s, ...changes } : s));
    setBusy(true);
    update({ boosted: next, count: Math.max(0, state.count + (next ? 1 : -1)) });
    try {
      const result = await setBoosted(token, post, next);
      update({ boosted: result.boostedByMe, count: result.boostCount });
    } catch {
      update({ boosted: state.boosted, count: state.count });
    } finally {
      setBusy(false);
    }
  }

  return { boosted: state.boosted, count: state.count, toggle };
}

function fromPost(post) {
  return { id: post?.id, boosted: Boolean(post?.boostedByMe), count: post?.boostCount ?? 0 };
}
