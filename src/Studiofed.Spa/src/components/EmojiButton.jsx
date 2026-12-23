import { useEffect, useRef, useState } from 'react';
import { flushSync } from 'react-dom';
import { listCustomEmojis } from '../api/emojis';

const PICKER_WIDTH = 360;
const PICKER_HEIGHT = 440;

// The picker and its data are big, so they load the first time someone opens it. Everything comes from this server.
async function createPicker(onSelect) {
  const [{ Picker }, { default: data }, custom] = await Promise.all([
    import('emoji-mart'),
    import('@emoji-mart/data/sets/15/native.json'),
    listCustomEmojis().catch(() => []),
  ]);
  return new Picker({
    data,
    custom: customCategories(custom, data),
    set: 'native',
    theme: 'dark',
    autoFocus: true,
    onEmojiSelect: emoji => onSelect(emoji.native ?? `:${emoji.name}:`, !emoji.native),
  });
}

function customCategories(emojis, data) {
  const groups = new Map();
  for (const emoji of emojis) {
    const name = emoji.category || 'Custom';
    if (!groups.has(name)) groups.set(name, []);
    // An id can't be shared with a Unicode emoji, or it would replace that one.
    const id = data.emojis[emoji.shortcode]?.skins[0].unified ? `${emoji.shortcode}_custom` : emoji.shortcode;
    groups.get(name).push({ id, name: emoji.shortcode, keywords: emoji.shortcode.split('_'), skins: [{ src: emoji.static_url }] });
  }
  return [...groups].map(([name, items]) => ({ id: `custom-${name}`, name, emojis: items }));
}

// A button that opens the emoji picker and puts the chosen emoji at the cursor of the text box with id `inputId`.
export function EmojiButton({ inputId, value, onChange, maxLength = Infinity }) {
  const [open, setOpen] = useState(false);
  const [place, setPlace] = useState('');
  const [error, setError] = useState('');
  const rootRef = useRef(null);
  const panelRef = useRef(null);
  const insertRef = useRef(null);

  function insert(emoji, spaced) {
    const input = document.getElementById(inputId);
    const start = input?.selectionStart ?? value.length;
    const end = input?.selectionEnd ?? start;
    // A shortcode only counts when it doesn't touch other words.
    const text = spaced ? `${start > 0 && !/\s/.test(value[start - 1]) ? ' ' : ''}${emoji} ` : emoji;
    const next = value.slice(0, start) + text + value.slice(end);
    const fits = next.length <= maxLength;
    // Applied at once, because the cursor jumps to the end when the value changes.
    flushSync(() => {
      setOpen(false);
      if (fits) onChange(next);
    });
    const caret = fits ? start + text.length : end;
    input?.focus();
    input?.setSelectionRange(caret, caret);
  }

  useEffect(() => { insertRef.current = insert; });

  useEffect(() => {
    if (!open) return undefined;
    let mounted = true;
    const panel = panelRef.current;
    createPicker((emoji, spaced) => insertRef.current(emoji, spaced))
      .then(picker => { if (mounted) panel.replaceChildren(picker); })
      .catch(() => { if (mounted) setError('Could not load the emoji.'); });

    const onPointer = e => { if (!rootRef.current?.contains(e.target)) setOpen(false); };
    const onKey = e => { if (e.key === 'Escape') setOpen(false); };
    document.addEventListener('pointerdown', onPointer);
    // Captured: the picker's search box keeps its key presses to itself.
    document.addEventListener('keydown', onKey, true);
    return () => {
      mounted = false;
      panel.replaceChildren();
      document.removeEventListener('pointerdown', onPointer);
      document.removeEventListener('keydown', onKey, true);
    };
  }, [open]);

  function toggle() {
    const box = rootRef.current.getBoundingClientRect();
    const above = box.bottom + PICKER_HEIGHT > window.innerHeight && box.top > PICKER_HEIGHT;
    const right = box.left + PICKER_WIDTH > window.innerWidth;
    setPlace(`${above ? ' emoji-picker--above' : ''}${right ? ' emoji-picker--right' : ''}`);
    setError('');
    setOpen(o => !o);
  }

  return (
    <span className="emoji-button" ref={rootRef}>
      <button className="icon-btn icon-btn--sm" type="button" aria-label="Insert emoji" title="Insert emoji" aria-haspopup="dialog" aria-expanded={open} onClick={toggle}>
        <svg aria-hidden="true"><use href="#i-smile" /></svg>
      </button>
      {open && (
        <span className={`emoji-picker${place}`} role="dialog" aria-label="Emoji">
          {error ? <span className="muted">{error}</span> : <span ref={panelRef} className="muted">Loading…</span>}
        </span>
      )}
    </span>
  );
}
