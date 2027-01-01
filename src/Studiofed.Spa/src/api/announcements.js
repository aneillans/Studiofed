import { request } from './request';

// The announcements showing now, newest first: [{ id, html, audience, startsUtc, endsUtc, publishedUtc, read }].
// Signed out, only public ones; signed in, also those for users, less the ones dismissed.
export const fetchAnnouncements = token => request('/announcements', { token });

export const dismissAnnouncement = (id, token) => request(`/announcements/${id}/dismiss`, { method: 'POST', token });
