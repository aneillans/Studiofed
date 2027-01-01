import { request } from './request';

// Boosts a post to the caller's followers (or takes the boost back) and resolves to { boostCount, boostedByMe }.
// Posts kept from other servers go through /remote-posts, which also tells the author's server.
export function setBoosted(token, post, boosted) {
  const path = post.remote ? `/remote-posts/${post.id}/boost` : `/images/${post.id}/boost`;
  return request(path, { method: boosted ? 'POST' : 'DELETE', token });
}

// Only public and unlisted posts can be boosted, as on Mastodon.
export function canBoost(post) {
  return Boolean(post) && (post.remote ? post.visibility !== 'FollowersOnly' : ['Public', 'Unlisted'].includes(post.visibility));
}
