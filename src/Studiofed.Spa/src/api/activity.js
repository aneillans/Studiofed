import { request } from './request';

// The signed-in user's recent activity, newest first: follows, and appreciations, boosts and comments on their posts.
export const listActivity = (token, limit = 8) => request(`/profile/activity?limit=${limit}`, { token });
