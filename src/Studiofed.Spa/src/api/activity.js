import { getAuthBase } from '../contexts/AuthContext';

// The signed-in user's recent activity, newest first: follows, and appreciations, boosts and comments on their posts.
export async function listActivity(token, limit = 8) {
  const res = await fetch(`${getAuthBase()}/profile/activity?limit=${limit}`, {
    headers: { Authorization: `Bearer ${token}` },
  });
  if (!res.ok) throw new Error(`Could not load recent activity (${res.status})`);
  return res.json();
}
