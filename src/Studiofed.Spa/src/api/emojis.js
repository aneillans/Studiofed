import { getAuthBase } from '../contexts/AuthContext';

// This server's custom emoji for the picker, as Mastodon lists them: [{ shortcode, url, static_url, category }]
export async function listCustomEmojis() {
  const res = await fetch(`${getAuthBase()}/v1/custom_emojis`);
  if (!res.ok) throw new Error(`Request failed (${res.status})`);
  return res.json();
}
