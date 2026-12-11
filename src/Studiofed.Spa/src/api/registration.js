import { getAuthBase } from '../contexts/AuthContext';

async function call(path, { method = 'GET', body, token } = {}) {
  const res = await fetch(`${getAuthBase()}${path}`, {
    method,
    headers: {
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) throw new Error(data?.error || data?.message || data?.title || `Request failed (${res.status})`);
  return data;
}

// How sign-ups work here: mode (open, approval, closed), invitesEnabled, requireReason, emailConfirmation, closedMessage.
export const fetchRegistration = () => call('/auth/registration');

// Who an invite is from; rejects when the link can't be used.
export const fetchInvite = code => call(`/auth/invites/${encodeURIComponent(code)}`);

export const confirmEmail = token => call('/auth/confirm-email', { method: 'POST', body: { token } });

export const resendConfirmation = email => call('/auth/resend-confirmation', { method: 'POST', body: { email } });

export const fetchApplication = token => call(`/auth/application?token=${encodeURIComponent(token)}`);

export const replyToApplication = (token, text) => call('/auth/application/reply', { method: 'POST', body: { token, text } });

export const fetchInvites = token => call('/invites', { token });

export const createInvite = (token, invite) => call('/invites', { method: 'POST', body: invite, token });

export const expireInvite = (token, id) => call(`/invites/${id}`, { method: 'DELETE', token });
