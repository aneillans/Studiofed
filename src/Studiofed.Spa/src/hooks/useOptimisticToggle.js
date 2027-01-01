import { useState } from 'react';
import { useAuth } from '../contexts/AuthContext';
import { useToast } from '../contexts/ToastContext';

const NOT_SAVED = 'Couldn’t save that. Try again.';

// What to tell someone whose change wasn't saved, as a toast.
function explain(error, moved) {
  if (error.status === 401) return { text: 'Your session has ended. Sign in and try again.', to: '/auth', linkText: 'Sign in' };
  if (error.status === 403 && moved) return { text: error.message, to: '/profile?tab=settings', linkText: 'Settings' };
  if (error.status === 404 || error.status === 410) return { text: 'This post isn’t available any more.' };
  // Anything else the server refused, it explains.
  return { text: error.status >= 400 && error.status < 500 ? error.message : NOT_SAVED };
}

// Something the viewer can turn on and off on a post, with a count: a like or a boost. Starts from what the API sent
// with the post, in its fields `mine` and `total`. toggle() updates straight away and settles on the server's answer,
// which has the same two fields; if the request fails it goes back and says why. save(token, post, on) sends it, and
// has to stay the same.
export function useOptimisticToggle(post, token, { mine, total, save }) {
  const { user } = useAuth();
  const showToast = useToast();

  const fromPost = () => {
    const on = Boolean(post?.[mine]);
    const count = post?.[total] ?? 0;
    // sent: what the API's answer said, to tell when a newer one differs.
    return { id: post?.id, on, count, sent: `${post?.id} ${on} ${count}` };
  };

  const [state, setState] = useState(fromPost);
  // The id of the post whose change is being saved.
  const [busy, setBusy] = useState(null);

  // Another post in the same component (stepping through a gallery), or the same one loaded again with a different
  // answer (for another viewer, say): start again from its numbers. While a change to it is being saved, the answer
  // is only kept, in case the change fails.
  const sent = fromPost();
  if (post && state.sent !== sent.sent) {
    setState(busy === post.id && state.id === post.id ? { ...state, sent: sent.sent, newer: sent } : sent);
  }

  async function toggle() {
    if (!token || !post || busy) return;
    const id = post.id;
    const next = !state.on;
    const update = changes => setState(s => (s.id === id ? { ...s, ...changes } : s));
    setBusy(id);
    update({ on: next, count: Math.max(0, state.count + (next ? 1 : -1)) });
    try {
      const result = await save(token, post, next);
      update({ on: result[mine], count: result[total], newer: undefined });
      // Accepted, but it didn't take.
      if (result[mine] !== next) showToast({ text: NOT_SAVED, failed: true });
    } catch (error) {
      setState(s => (s.id === id ? s.newer ?? { ...s, on: state.on, count: state.count } : s));
      showToast({ ...explain(error, Boolean(user?.movedToUri)), failed: true });
    } finally {
      setBusy(null);
    }
  }

  return { on: state.on, count: state.count, toggle };
}
