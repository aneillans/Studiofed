import { getAuthBase } from '../contexts/AuthContext';

async function get(path, token) {
  const res = await fetch(`${getAuthBase()}${path}`, token ? { headers: { Authorization: `Bearer ${token}` } } : undefined);
  if (!res.ok) throw new Error(`Request failed (${res.status})`);
  return res.json();
}

// The server rules, in order: [{ id, text, hint }].
export const fetchRules = () => get('/instance/rules');

// 'about', 'privacy-policy' or 'terms-of-service': { title, markdown, html, published, updatedUtc, effectiveDate, changelog }.
export const fetchPolicyPage = slug => get(`/instance/${slug}`);

// The suspended and limited servers, [{ domain, severity, comment }], or null when this server doesn't show them to
// this visitor (the API answers 404).
export async function fetchDomainBlocks(token) {
  try {
    return await get('/instance/domain-blocks', token);
  } catch {
    return null;
  }
}

// The admin's account as the about page shows it, or null when it isn't there (suspended, deleted or renamed).
export async function fetchContactAccount(username) {
  try {
    const user = await get(`/users/${encodeURIComponent(username)}`);
    return { ...user, kind: 'local', profileUrl: `/@${user.username}`, displayName: user.displayName || user.username };
  } catch {
    return null;
  }
}

export const POLICY_PAGES = [
  { slug: 'about', title: 'About' },
  { slug: 'privacy-policy', title: 'Privacy Policy' },
  { slug: 'terms-of-service', title: 'Terms of Service' },
];
