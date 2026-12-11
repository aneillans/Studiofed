import { getAuthBase } from '../contexts/AuthContext';

async function get(path) {
  const res = await fetch(`${getAuthBase()}${path}`);
  if (!res.ok) throw new Error(`Request failed (${res.status})`);
  return res.json();
}

// The server rules, in order: [{ id, text, hint }].
export const fetchRules = () => get('/instance/rules');

// 'privacy-policy' or 'terms-of-service': { title, markdown, html, published, updatedUtc, effectiveDate, changelog }.
export const fetchPolicyPage = slug => get(`/instance/${slug}`);

export const POLICY_PAGES = [
  { slug: 'privacy-policy', title: 'Privacy Policy' },
  { slug: 'terms-of-service', title: 'Terms of Service' },
];
