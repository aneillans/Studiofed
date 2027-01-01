import { useSensitive } from '../hooks/useSensitive';
import { blurHashUrl } from '../utils/blurhash';
import { EmojiText } from './EmojiText';

// Blurs media the author marked sensitive (or put behind a content warning) until someone chooses to see it.
// Pass state (from useSensitive) to share the reveal with the caption; without it the cover keeps its own.
// With interactive off (inside a link, where a button can't go) it only blurs and labels. The feed puts a CoverButton
// over the link, so it turns the label off too; from a grid, the post's own page lets people reveal it.
// When the image has a blurHash (the cover's, unless one is passed), that stands in for it while hidden, so the
// image itself isn't even downloaded until someone chooses to see it.
export function SensitiveCover({ post, state, interactive = true, label = true, blurHash, children }) {
  const own = useSensitive(post);
  const { hideMedia, warning, reveal } = state ?? own;
  const placeholder = hideMedia ? blurHashUrl(blurHash ?? post?.blurHash) : null;

  return (
    <>
      {placeholder
        ? <span className="sensitive"><img className="sensitive__hash" src={placeholder} alt="" aria-hidden="true" /></span>
        : <span className={hideMedia ? 'sensitive is-hidden' : 'sensitive'}>{children}</span>}
      {hideMedia && (
        interactive ? (
          <CoverButton warning={warning} emojis={post?.emojis} onReveal={reveal} />
        ) : label && (
          <span className="sensitive__cover" aria-hidden="true"><strong>{warning ? 'Content warning' : 'Sensitive'}</strong></span>
        )
      )}
    </>
  );
}

// The cover itself, over whatever positioned element it's in, with the means to open it.
export function CoverButton({ warning, emojis, onReveal }) {
  return (
    <button className="sensitive__cover" type="button" onClick={onReveal}>
      <strong><EmojiText text={warning || 'Sensitive content'} emojis={emojis} /></strong>
      <span>Show</span>
    </button>
  );
}

// A content warning in place of text (a caption or a comment), with a button to read it.
export function WarningNotice({ warning, emojis, onReveal, className = '' }) {
  return (
    <p className={`content-warning ${className}`}>
      <svg aria-hidden="true"><use href="#i-info" /></svg>
      <span><EmojiText text={warning} emojis={emojis} /></span>
      <button type="button" className="content-warning__show" onClick={onReveal}>Show</button>
    </p>
  );
}

// The warning shown as a label above text that's been opened.
export function WarningLabel({ warning, emojis }) {
  return warning ? <span className="content-warning__label">CW · <EmojiText text={warning} emojis={emojis} /></span> : null;
}
