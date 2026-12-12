import { getAuthBase } from '../contexts/AuthContext';

// Boosts a post to the caller's followers (or takes the boost back) and resolves to { boostCount, boostedByMe }.
// Posts kept from other servers go through /remote-posts, which also tells the author's server.
export async function setBoosted(token, post, boosted) {
  const path = post.remote ? `/remote-posts/${post.id}/boost` : `/images/${post.id}/boost`;
  const res = await fetch(`${getAuthBase()}${path}`, {
    method: boosted ? 'POST' : 'DELETE',
    headers: { Authorization: `Bearer ${token}` },
  });
  if (!res.ok) throw new Error(`Could not save the boost (${res.status})`);
  return res.json();
}

// Only public and unlisted posts can be boosted, as on Mastodon.
export function canBoost(post) {
  return Boolean(post) && (post.remote ? post.visibility !== 'FollowersOnly' : ['Public', 'Unlisted'].includes(post.visibility));
}
