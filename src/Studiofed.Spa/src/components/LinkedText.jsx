import { Link } from 'react-router-dom';

// The same rule the server uses to find hashtags in a caption (PostTags.Hashtag).
const HASHTAG = /(?<=^|[^\p{L}\p{N}_/#&)])#([\p{L}\p{N}_]*[\p{L}_][\p{L}\p{N}_]*)/gu;

// A bare web address. Trailing punctuation that usually ends a sentence is left out of the link.
const URL_PATTERN = /\bhttps?:\/\/[^\s<>"]+[^\s<>".,;:!?'")\]]/gi;

function linkHashtags(text, offset, parts) {
  let at = 0;
  for (const match of text.matchAll(HASHTAG)) {
    if (match.index > at) parts.push(text.slice(at, match.index));
    parts.push(
      <Link key={`t${offset + match.index}`} className="hashtag-link" to={`/explore?tag=${encodeURIComponent(match[1].toLowerCase())}`}>
        {match[0]}
      </Link>
    );
    at = match.index + match[0].length;
  }
  if (at < text.length) parts.push(text.slice(at));
}

// Plain text with its web addresses and hashtags linked, hashtags to their Explore page.
// Line breaks are kept as text: the container decides whether they show (white-space: pre-line).
export function LinkedText({ text }) {
  if (!text) return null;
  const parts = [];
  let at = 0;
  for (const match of text.matchAll(URL_PATTERN)) {
    if (match.index > at) linkHashtags(text.slice(at, match.index), at, parts);
    parts.push(
      <a key={`u${match.index}`} className="hashtag-link" href={match[0]} target="_blank" rel="noopener noreferrer nofollow ugc">
        {match[0]}
      </a>
    );
    at = match.index + match[0].length;
  }
  if (at < text.length) linkHashtags(text.slice(at), at, parts);
  return <>{parts}</>;
}
