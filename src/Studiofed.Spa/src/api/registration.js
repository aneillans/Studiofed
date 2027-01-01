import { request } from './request';

// How sign-ups work here: mode (open, approval, closed), invitesEnabled, requireReason, emailConfirmation, closedMessage.
export const fetchRegistration = () => request('/auth/registration');

// Who an invite is from; rejects when the link can't be used.
export const fetchInvite = code => request(`/auth/invites/${encodeURIComponent(code)}`);

export const confirmEmail = token => request('/auth/confirm-email', { method: 'POST', body: { token } });

export const resendConfirmation = email => request('/auth/resend-confirmation', { method: 'POST', body: { email } });

export const fetchApplication = token => request(`/auth/application?token=${encodeURIComponent(token)}`);

export const replyToApplication = (token, text) => request('/auth/application/reply', { method: 'POST', body: { token, text } });

export const fetchInvites = token => request('/invites', { token });

export const createInvite = (token, invite) => request('/invites', { method: 'POST', body: invite, token });

export const expireInvite = (token, id) => request(`/invites/${id}`, { method: 'DELETE', token });
