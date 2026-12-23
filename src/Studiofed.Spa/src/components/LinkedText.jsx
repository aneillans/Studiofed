import { Fragment } from 'react';
import { Link } from 'react-router-dom';
import { EmojiText } from './EmojiText';

// The same rule the server uses to find hashtags in a caption (PostTags.Hashtag).
const HASHTAG = /(?<=^|[^\p{L}\p{N}_/#&)])#([\p{L}\p{N}_]*[\p{L}_][\p{L}\p{N}_]*)/gu;

// A bare web address. Trailing punctuation that usually ends a sentence is left out of the link.
const URL_PATTERN = /\bhttps?:\/\/[^\s<>"]+[^\s<>".,;:!?'")\]]/gi;

// A full fediverse handle, @user@server. The server needs a dot, and a full stop ending the sentence stays out.
// The same rule as the server's (Mentions.Pattern).
const MENTION = /(?<![\p{L}\p{N}_/=.@-])@([a-z0-9_]+(?:[.-]+[a-z0-9_]+)*)@((?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z][a-z0-9-]*[a-z0-9])(?![\p{L}\p{N}_@])/giu;

// A bare @name: someone on this server, when the text was written here.
const LOCAL_MENTION = /(?<![\p{L}\p{N}_/=.@-])@([a-z0-9_]+)(?![\p{L}\p{N}_@]|[.-]+[\p{L}\p{N}_])/giu;

const REMOTE_TEXT = new RegExp(`${HASHTAG.source}|${MENTION.source}`, 'giu');
const LOCAL_TEXT = new RegExp(`${REMOTE_TEXT.source}|${LOCAL_MENTION.source}`, 'giu');

// People here have their page at /@name; anyone else's is /@name@server.
function profilePath(username, server) {
  const host = server?.toLowerCase();
  return !host || host === window.location.hostname ? `/@${username}` : `/@${username}@${host}`;
}

// Where a bare @name in remote text goes: the account its Mention tag named (handle @user@server), if any.
function mentionedPath(localName, mentions) {
  const handle = mentions?.find(m => m.written === localName.toLowerCase())?.handle;
  const [, username, server] = handle?.match(/^@?([^@]+)@(.+)$/) || [];
  return username ? profilePath(username, server) : null;
}

function linkTagsAndMentions(text, offset, parts, remote, mentions) {
  let at = 0;
  for (const match of text.matchAll(remote && !mentions?.length ? REMOTE_TEXT : LOCAL_TEXT)) {
    const [shown, tag, username, server, localName] = match;
    const to = tag
      ? `/explore?tag=${encodeURIComponent(tag.toLowerCase())}`
      : localName && remote ? mentionedPath(localName, mentions) : profilePath(username ?? localName, server);
    if (!to) continue;
    if (match.index > at) parts.push(text.slice(at, match.index));
    parts.push(
      <Link key={`t${offset + match.index}`} className="hashtag-link" to={to}>
        {shown}
      </Link>
    );
    at = match.index + shown.length;
  }
  if (at < text.length) parts.push(text.slice(at));
}

// Plain text with its web addresses, hashtags and handles linked: hashtags to their Explore page, handles
// to the person's profile page. With remote, the text came from another server, where a bare @name is someone there,
// so only full handles are linked, and bare names its Mention tags say who they are (`mentions`: { written, handle }).
// Line breaks are kept as text: the container decides whether they show (white-space: pre-line).
// `emojis` are the custom emoji the text uses (see EmojiText).
export function LinkedText({ text, remote = false, emojis, mentions }) {
  if (!text) return null;
  const parts = [];
  let at = 0;
  for (const match of text.matchAll(URL_PATTERN)) {
    if (match.index > at) linkTagsAndMentions(text.slice(at, match.index), at, parts, remote, mentions);
    parts.push(
      <a key={`u${match.index}`} className="hashtag-link" href={match[0]} target="_blank" rel="noopener noreferrer nofollow ugc">
        {match[0]}
      </a>
    );
    at = match.index + match[0].length;
  }
  if (at < text.length) linkTagsAndMentions(text.slice(at), at, parts, remote, mentions);
  return <>{parts.map((part, i) => (typeof part === 'string' ? <Fragment key={`s${i}`}><EmojiText text={part} emojis={emojis} /></Fragment> : part))}</>;
}
