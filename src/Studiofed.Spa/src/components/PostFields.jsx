import { useId, useState } from 'react';
import { MAX_CONTENT_WARNING_LENGTH, MAX_TAGS, VISIBILITY_HINTS, normalizeTag, visibilityLabel } from '../config/postOptions';
import { LICENSES } from '../config/licenses';
import { isComposing } from '../utils/keyboard';
import { EmojiButton } from './EmojiButton';

// Tag chips with a text box. A tag is added on Enter, comma or leaving the box, normalized as the server does.
export function TagInput({ id, tags, onChange }) {
  const [draft, setDraft] = useState('');

  function commit() {
    const name = normalizeTag(draft);
    setDraft('');
    if (!name || tags.includes(name) || tags.length >= MAX_TAGS) return;
    onChange([...tags, name]);
  }

  return (
    <>
      <input
        className="input"
        id={id}
        placeholder={tags.length >= MAX_TAGS ? `Up to ${MAX_TAGS} tags` : 'Add a tag and press Enter'}
        value={draft}
        onChange={e => setDraft(e.target.value)}
        onKeyDown={e => {
          if (isComposing(e)) return;
          if (e.key === 'Enter' || e.key === ',') {
            e.preventDefault();
            commit();
          }
        }}
        onBlur={commit}
      />
      {tags.length > 0 && (
        <div className="tag-list">
          {tags.map(tag => (
            <span key={tag} className="chip chip--tag" data-tag={tag}>
              {tag}
              <button
                type="button"
                className="tag-remove"
                aria-label={`Remove tag ${tag}`}
                onClick={() => onChange(tags.filter(t => t !== tag))}
              >
                <svg aria-hidden="true"><use href="#i-x" /></svg>
              </button>
            </span>
          ))}
        </div>
      )}
    </>
  );
}

// value is one of VISIBILITY_HINTS' keys. children go below, for what a choice would mean.
export function VisibilityPicker({ value, onChange, children }) {
  const labelId = useId();
  return (
    <div className="field">
      <span id={labelId} className="field__label">Who can see this</span>
      <div className="row" role="group" aria-labelledby={labelId}>
        {Object.keys(VISIBILITY_HINTS).map(v => (
          <button
            key={v}
            type="button"
            className={`chip${value === v ? ' is-on' : ''}`}
            aria-pressed={value === v}
            onClick={() => onChange(v)}
          >
            {visibilityLabel(v)}
          </button>
        ))}
      </div>
      {VISIBILITY_HINTS[value] && (
        <p className="visibility-hint">
          <svg aria-hidden="true"><use href="#i-info" /></svg>
          <span>{VISIBILITY_HINTS[value]}</span>
        </p>
      )}
      {children}
    </div>
  );
}

// Sensitive flag and content warning for the upload and edit forms. A content warning always hides the images,
// so the box is ticked and locked while there is one (as on Mastodon).
// The licence the photos are shared under. With licence watermarks on (the default), it's drawn along the bottom of each image.
export function LicensePicker({ id, value, onChange }) {
  const current = LICENSES.find(l => l.code === value);
  return (
    <div className="field">
      <label htmlFor={id}>Licence</label>
      <select id={id} className="input" value={value} onChange={e => onChange(e.target.value)}>
        {LICENSES.map(l => <option key={l.code} value={l.code}>{l.name}</option>)}
      </select>
      {current && <span className="field-hint">{current.hint}</span>}
    </div>
  );
}

export function SensitivityFields({ idPrefix, sensitive, contentWarning, onSensitiveChange, onContentWarningChange }) {
  const warned = contentWarning.trim().length > 0;
  return (
    <div className="stack stack--sm">
      <label className="profile-toggle" htmlFor={`${idPrefix}-sensitive`}>
        <input
          id={`${idPrefix}-sensitive`}
          type="checkbox"
          checked={sensitive || warned}
          disabled={warned}
          onChange={e => onSensitiveChange(e.target.checked)}
        />
        <span>
          <strong>Mark as sensitive</strong>
          <span className="field-hint">The photos are blurred until someone chooses to see them, here and on other servers.</span>
        </span>
      </label>
      <div className="field">
        <label htmlFor={`${idPrefix}-content-warning`}>Content warning <span className="muted">(optional)</span></label>
        <input
          className="input"
          id={`${idPrefix}-content-warning`}
          placeholder="Shown instead of the post until someone opens it"
          maxLength={MAX_CONTENT_WARNING_LENGTH}
          value={contentWarning}
          onChange={e => onContentWarningChange(e.target.value)}
        />
        <EmojiButton inputId={`${idPrefix}-content-warning`} value={contentWarning} onChange={onContentWarningChange} maxLength={MAX_CONTENT_WARNING_LENGTH} />
      </div>
    </div>
  );
}
