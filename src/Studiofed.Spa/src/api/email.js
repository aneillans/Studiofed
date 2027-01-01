import { request } from './request';

// The account's email address (/api/auth/email).

// { email, pendingEmail }: the address, and the one waiting to be confirmed.
export const getEmail = token => request('/auth/email', { token });
// Answers { status }: 'confirm-email' (a link was sent to the new address) or 'changed' (the server sends no email).
export const changeEmail = (token, email, password, stepUp) => request('/auth/email', { method: 'POST', token, body: { email, password, stepUp } });
export const cancelEmailChange = token => request('/auth/email', { method: 'DELETE', token });
export const confirmNewEmail = linkToken => request('/auth/email/confirm', { method: 'POST', body: { token: linkToken } });
