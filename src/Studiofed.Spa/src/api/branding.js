import { request } from './request';

// { name, logoUrl, landing: 'default' | 'custom' | 'wall', introHeadline, introText, contactUsername, contactEmail }
export const fetchBranding = () => request('/instance/branding');

// The admin endpoints answer with the branding as now shown.
export const saveBranding = (token, edit) => request('/ops/branding', { method: 'PUT', token, body: edit });

export function uploadLogo(token, file) {
  const body = new FormData();
  body.append('file', file);
  return request('/ops/branding/logo', { method: 'POST', token, body });
}

export const removeLogo = token => request('/ops/branding/logo', { method: 'DELETE', token });
