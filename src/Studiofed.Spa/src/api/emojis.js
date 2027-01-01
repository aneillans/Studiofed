import { request } from './request';

// This server's custom emoji for the picker, as Mastodon lists them: [{ shortcode, url, static_url, category }]
export const listCustomEmojis = () => request('/v1/custom_emojis');
