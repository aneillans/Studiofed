import { getAuthBase } from '../contexts/AuthContext';

// { name, logoUrl, landing: 'default' | 'custom' | 'wall', introHeadline, introText, contactUsername, contactEmail }
export async function fetchBranding() {
  const res = await fetch(`${getAuthBase()}/instance/branding`);
  if (!res.ok) throw new Error(`Request failed (${res.status})`);
  return res.json();
}

// The admin endpoints answer with the branding as now shown.
async function ops(token, path, init) {
  const res = await fetch(`${getAuthBase()}/ops/branding${path}`, { ...init, headers: { Authorization: `Bearer ${token}`, ...init.headers } });
  const data = await res.json().catch(() => null);
  if (!res.ok) throw new Error(data?.message || data?.title || `Request failed (${res.status})`);
  return data;
}

export const saveBranding = (token, edit) =>
  ops(token, '', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(edit) });

export function uploadLogo(token, file) {
  const body = new FormData();
  body.append('file', file);
  return ops(token, '/logo', { method: 'POST', body });
}

export const removeLogo = token => ops(token, '/logo', { method: 'DELETE' });
