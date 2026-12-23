import { getAuthBase } from '../contexts/AuthContext';

// The announcements showing now, newest first: [{ id, html, audience, startsUtc, endsUtc, publishedUtc, read }].
// Signed out, only public ones; signed in, also those for users, less the ones dismissed.
export async function fetchAnnouncements(token) {
  const res = await fetch(`${getAuthBase()}/announcements`, token ? { headers: { Authorization: `Bearer ${token}` } } : undefined);
  if (!res.ok) throw new Error(`Request failed (${res.status})`);
  return res.json();
}

export async function dismissAnnouncement(id, token) {
  const res = await fetch(`${getAuthBase()}/announcements/${id}/dismiss`, { method: 'POST', headers: { Authorization: `Bearer ${token}` } });
  if (!res.ok) throw new Error(`Request failed (${res.status})`);
}
