import { resolveMediaUrl } from '../contexts/AuthContext';
import { usePlayback } from '../hooks/usePlayback';

// Where a :shortcode: counts as an emoji. The same rule as the server's (CustomEmojis.Pattern), which is Mastodon's.
const SHORTCODE = /(?<![\p{L}\p{M}\p{Nd}:]):([a-zA-Z0-9_]{2,}):(?![\p{L}\p{M}\p{Nd}:])/gu;

// An animated emoji holds still until the pointer is over it, unless the viewer lets animations play.
function Emoji({ emoji }) {
  const { playing, hover } = usePlayback(emoji.url !== emoji.staticUrl);
  const name = `:${emoji.shortcode}:`;
  return <img className="emoji" src={resolveMediaUrl(playing ? emoji.url : emoji.staticUrl)} alt={name} title={name} draggable={false} {...hover} />;
}

// Plain text with its custom emoji shown as images. `emojis` comes with the text in the API's response; a shortcode
// that isn't in it stays as text.
export function EmojiText({ text, emojis }) {
  if (!text || !emojis?.length) return text || null;
  const parts = [];
  let at = 0;
  for (const match of text.matchAll(SHORTCODE)) {
    const emoji = emojis.find(e => e.shortcode === match[1]);
    if (!emoji) continue;
    if (match.index > at) parts.push(text.slice(at, match.index));
    parts.push(<Emoji key={match.index} emoji={emoji} />);
    at = match.index + match[0].length;
  }
  if (at < text.length) parts.push(text.slice(at));
  return <>{parts}</>;
}
