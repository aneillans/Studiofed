import { useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { formatVisibility, getAuthBase } from '../contexts/AuthContext';
import { MAX_ALT_TEXT_LENGTH, MAX_CAPTION_LENGTH } from '../config/postOptions';
import { EmojiButton } from './EmojiButton';
import { LicensePicker, SensitivityFields, TagInput, VisibilityPicker } from './PostFields';
import { DEFAULT_LICENSE } from '../config/licenses';
import { postImages } from '../api/posts';
import { isRestrictedVisibility } from '../contexts/AuthContext';
import { MediaImage } from './MediaImage';

// From the fewest people to the most.
const AUDIENCES = ['Private', 'Followers', 'Unlisted', 'Public'];

// Edits a post's caption, alt text, tags, visibility, licence, sensitive flag and content warning. onSaved receives the post as the API returns it.
export function PostEditForm({ post, token, onSaved, onCancel }) {
  // The post the form was filled in from. The page can fetch it again meanwhile, with someone else's edit in it.
  const [original] = useState(post);
  const [caption, setCaption] = useState(post.caption || '');
  const images = postImages(post);
  const several = images.length > 1;
  // Alt text per image, keyed by image id.
  const [altTexts, setAltTexts] = useState(() => Object.fromEntries(images.map(m => [m.id, m.altText || ''])));
  const [tags, setTags] = useState(post.tags || []);
  const [visibility, setVisibility] = useState(formatVisibility(post.visibility));
  const [sensitive, setSensitive] = useState(Boolean(post.sensitive));
  const [contentWarning, setContentWarning] = useState(post.contentWarning || '');
  const [license, setLicense] = useState(post.license?.code || DEFAULT_LICENSE);
  const [saving, setSaving] = useState(false);
  const navigate = useNavigate();

  const widened = AUDIENCES.indexOf(visibility) - AUDIENCES.indexOf(formatVisibility(original.visibility));

  // Only what was changed here, so an edit made on another device meanwhile is kept.
  function changes() {
    const changed = {};
    if (caption.trim() !== (original.caption || '').trim()) changed.caption = caption.trim();
    if (JSON.stringify(tags) !== JSON.stringify(original.tags || [])) changed.tags = tags;
    if (widened !== 0) changed.visibility = visibility;
    if (license !== (original.license?.code || DEFAULT_LICENSE)) changed.license = license;
    if (sensitive !== Boolean(original.sensitive) || contentWarning.trim() !== (original.contentWarning || '')) {
      changed.sensitive = sensitive;
      changed.contentWarning = contentWarning.trim();
    }

    const described = postImages(original)
      .map(m => ({ id: m.id, altText: (altTexts[m.id] || '').trim(), before: m.altText || '' }))
      .filter(m => m.altText !== m.before);
    if (described.length > 0) {
      if (post.media?.length) changed.media = described.map(({ id, altText }) => ({ id, altText }));
      else changed.altText = described[0].altText;
    }

    return changed;
  }

  // Opens a new draft with what's in the form. This post stays as it is.
  function postAsNew() {
    navigate('/upload', {
      state: {
        copy: {
          postId: post.id,
          caption,
          tags,
          visibility,
          license,
          sensitive,
          contentWarning,
          images: images.map(m => ({ id: m.id, altText: altTexts[m.id] || '' })),
        },
      },
    });
  }
  const [error, setError] = useState('');

  async function save(e) {
    e.preventDefault();
    if (!caption.trim()) {
      setError('A caption is required.');
      return;
    }

    const changed = changes();
    if (Object.keys(changed).length === 0) {
      onCancel();
      return;
    }

    setSaving(true);
    setError('');
    try {
      const res = await fetch(`${getAuthBase()}/images/${post.id}`, {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${token}` },
        body: JSON.stringify(changed),
      });
      const data = await res.json().catch(() => null);
      if (!res.ok) throw new Error(data?.detail || data?.error || `Could not save changes (${res.status})`);
      onSaved(data);
    } catch (err) {
      setError(err.message || 'Could not save changes');
      setSaving(false);
    }
  }

  return (
    <form className="post-edit stack stack--md" onSubmit={save} aria-label="Edit image details">
      <div className="field">
        <label htmlFor="edit-caption">Caption</label>
        <textarea
          className="input"
          id="edit-caption"
          rows={3}
          maxLength={MAX_CAPTION_LENGTH}
          value={caption}
          onChange={e => setCaption(e.target.value)}
        />
        <div className="field__foot">
          <EmojiButton inputId="edit-caption" value={caption} onChange={setCaption} maxLength={MAX_CAPTION_LENGTH} />
          <span className="char-count">{caption.length} / {MAX_CAPTION_LENGTH}</span>
        </div>
      </div>

      {images.map((image, i) => (
        <div key={image.id} className={several ? 'field post-edit__alt' : 'field'}>
          {several && (
            <span className="post-edit__thumb photo" aria-hidden="true">
              <MediaImage url={image.url} alt="" restricted={isRestrictedVisibility(post.visibility)} token={token} width={480} sizes="56px" />
            </span>
          )}
          <span className="stack" style={{ flex: 1, minWidth: 0 }}>
            <label htmlFor={`edit-alt-text-${i}`}>{several ? `Alt text for image ${i + 1}` : 'Alt text'}</label>
            <input
              className="input"
              id={`edit-alt-text-${i}`}
              placeholder="Describe the image for accessibility"
              maxLength={MAX_ALT_TEXT_LENGTH}
              value={altTexts[image.id] || ''}
              onChange={e => setAltTexts(prev => ({ ...prev, [image.id]: e.target.value }))}
            />
          </span>
        </div>
      ))}

      <div className="field">
        <label htmlFor="edit-tags">Tags</label>
        <TagInput id="edit-tags" tags={tags} onChange={setTags} />
      </div>

      <div className="field">
        <label>Who can see this</label>
        <VisibilityPicker value={visibility} onChange={setVisibility} />
        {post.federated && widened < 0 && (
          <p className="post-edit__notice" role="status">
            Other servers have this post. Those that lose it now may refuse it later, even if you make it public again.
          </p>
        )}
        {post.federated && widened > 0 && (
          <div className="post-edit__notice" role="status">
            <p>
              Other servers have been sent this post before, and some may not show it to more people now. A new post
              reaches them all, but starts without this one’s likes and comments. This one stays as it is.
            </p>
            <button className="btn btn--sm" type="button" onClick={postAsNew} disabled={saving}>Post as new</button>
          </div>
        )}
      </div>

      <LicensePicker id="edit-license" value={license} onChange={setLicense} />

      <SensitivityFields
        idPrefix="edit"
        sensitive={sensitive}
        contentWarning={contentWarning}
        onSensitiveChange={setSensitive}
        onContentWarningChange={setContentWarning}
      />

      {error && <div className="auth-error" role="alert">{error}</div>}

      <div className="row">
        <button className="btn btn--primary btn--sm" type="submit" disabled={saving}>
          {saving ? 'Saving…' : 'Save changes'}
        </button>
        <button className="btn btn--sm" type="button" onClick={onCancel} disabled={saving}>
          Cancel
        </button>
      </div>
    </form>
  );
}
