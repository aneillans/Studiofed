import { Link } from 'react-router-dom';

// The same rule the server uses to find hashtags in a caption (PostTags.Hashtag).
const HASHTAG = /(?<=^|[^\p{L}\p{N}_/#&)])#([\p{L}\p{N}_]*[\p{L}_][\p{L}\p{N}_]*)/gu;

// Plain text with its hashtags linked to their Explore page.
export function LinkedText({ text }) {
  if (!text) return null;
  const parts = [];
  let at = 0;
  for (const match of text.matchAll(HASHTAG)) {
    if (match.index > at) parts.push(text.slice(at, match.index));
    parts.push(
      <Link key={match.index} className="hashtag-link" to={`/explore?tag=${encodeURIComponent(match[1].toLowerCase())}`}>
        {match[0]}
      </Link>
    );
    at = match.index + match[0].length;
  }
  if (at < text.length) parts.push(text.slice(at));
  return <>{parts}</>;
}
