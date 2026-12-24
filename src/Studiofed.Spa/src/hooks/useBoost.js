import { useState } from 'react';
import { setBoosted } from '../api/boosts';

// A post's boost count and the viewer's own boost, starting from what the API sent with the post. toggle() updates
// straight away and settles on the server's answer, or goes back if the request fails.
export function useBoost(post, token) {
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
    const next = !state.boosted;
    const update = changes => setState(s => (s.id === id ? { ...s, ...changes } : s));
    setBusy(id);
    update({ boosted: next, count: Math.max(0, state.count + (next ? 1 : -1)) });
    try {
      const result = await setBoosted(token, post, next);
      update({ boosted: result.boostedByMe, count: result.boostCount, newer: undefined });
    } catch {
      setState(s => (s.id === id ? s.newer ?? { ...s, boosted: state.boosted, count: state.count } : s));
    } finally {
      setBusy(null);
    }
  }

  return { boosted: state.boosted, count: state.count, toggle };
}

function fromPost(post) {
  const boosted = Boolean(post?.boostedByMe);
  const count = post?.boostCount ?? 0;
  // sent: what the API's answer said, to tell when a newer one differs.
  return { id: post?.id, boosted, count, sent: `${post?.id} ${boosted} ${count}` };
}
