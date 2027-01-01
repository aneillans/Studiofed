import { useEffect, useRef, useState } from 'react';
import { Link, useBlocker, useLocation, useNavigate } from 'react-router-dom';
import { useAuth, getAuthBase } from '../contexts/AuthContext';
import { useToast } from '../contexts/ToastContext';
import { send } from '../api/request';
import { IMAGE_ACCEPT, IMAGE_FORMATS, MAX_ALT_TEXT_LENGTH, MAX_CAPTION_LENGTH, mayBeImage } from '../config/postOptions';
import { DEFAULT_POST_LIMITS, fetchPostLimits } from '../api/posts';
import { ConfirmDialog } from '../components/ConfirmDialog';
import { EmojiButton } from '../components/EmojiButton';
import { AccountLoading } from '../components/SessionNotice';
import { LicensePicker, SensitivityFields, TagInput, VisibilityPicker } from '../components/PostFields';
import { DEFAULT_LICENSE } from '../config/licenses';
import { newSubmissionKey } from '../utils/submissionKey';
import { useDocumentTitle } from '../hooks/useDocumentTitle';

function formatUploadLimit(bytes) {
  return `${(bytes / 1_000_000).toFixed(0)} MB`;
}

// How long the confirmation shows before the new post opens.
const PUBLISHED_PAUSE_MS = 2200;

let nextItemId = 0;

// The images of one of the person's own posts as they uploaded them, for posting it anew.
async function fetchOriginals(copy, token, signal) {
  return Promise.all(copy.images.map(async (image, i) => {
    const res = await fetch(`${getAuthBase()}/media/${copy.postId}/${image.id}/original`, { headers: { Authorization: `Bearer ${token}` }, signal });
    if (!res.ok) throw new Error(`Could not fetch image ${i + 1} (${res.status})`);
    const blob = await res.blob();
    const extension = blob.type.split('/')[1]?.replace('jpeg', 'jpg') || 'jpg';
    return { file: new File([blob], `image-${i + 1}.${extension}`, { type: blob.type }), altText: image.altText };
  }));
}

// An image about to be posted, or a note where this browser can't show its format (HEIC, in most).
function Preview({ item, alt, note }) {
  const [failed, setFailed] = useState(false);
  return failed
    ? <span className="upload-nopreview">{note}</span>
    : <img src={item.previewUrl} alt={alt} onError={() => setFailed(true)} />;
}

export function UploadPage() {
  const { user, sessionPending } = useAuth();
  useDocumentTitle('New work');

  // The form takes its starting values from the account, so it waits for the account to load.
  if (user) return <UploadForm />;

  return (
    <main>
      <header className="topbar">
        <h1 className="topbar__title">New work</h1>
      </header>
      {sessionPending ? <AccountLoading /> : (
        <div style={{ padding: '60px 24px', textAlign: 'center' }}>
          <p style={{ color: 'var(--muted)', marginBottom: '20px' }}>
            You need to be signed in to publish work.
          </p>
          <Link className="btn btn--primary" to="/auth">Sign in</Link>
        </div>
      )}
    </main>
  );
}

function UploadForm() {
  const { user, token } = useAuth();
  const showToast = useToast();
  const navigate = useNavigate();
  // A post to start from, when it's being posted anew (PostEditForm). As it was when the page opened: following a link to
  // this page again keeps the draft.
  const location = useLocation();
  const [copy] = useState(() => location.state?.copy);
  const [copying, setCopying] = useState(Boolean(copy));

  // The images in post order; the first is the cover. Each keeps its own preview URL and alt text.
  const [items, setItems] = useState([]);
  const [selected, setSelected] = useState(0);
  const [limits, setLimits] = useState(DEFAULT_POST_LIMITS);
  const [isDrag, setIsDrag] = useState(false);
  const [dragFrom, setDragFrom] = useState(null);
  const [caption, setCaption] = useState(copy?.caption || '');
  const [tags, setTags] = useState(copy?.tags || []);
  const [visibility, setVisibility] = useState(copy?.visibility || 'Public');
  // Starts from the account's "mark sensitive by default" setting, as Mastodon's composer does.
  const [sensitive, setSensitive] = useState(copy ? Boolean(copy.sensitive) : Boolean(user.markSensitiveByDefault));
  const [contentWarning, setContentWarning] = useState(copy?.contentWarning || '');
  // Starts from the account's default licence (Settings).
  const [license, setLicense] = useState(copy?.license || user.defaultLicense || DEFAULT_LICENSE);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState('');
  // The new post's page, once published. The form stays closed from then until that page opens.
  const [published, setPublished] = useState('');
  // Sent with every try at publishing this draft: one whose answer was lost may have made the post. `drafts` holds what
  // each try that may have made it sent, to tell whether that post is the one now in the form.
  const submission = useRef(null);
  // The page of a post an earlier try made, when the form has changed since.
  const [earlierPost, setEarlierPost] = useState('');
  const fileInputRef = useRef(null);
  const itemsRef = useRef(items);
  const openRef = useRef(true);

  useEffect(() => {
    let mounted = true;
    fetchPostLimits().then(value => { if (mounted) setLimits(value); });
    return () => { mounted = false; };
  }, []);

  useEffect(() => {
    if (!copy) return undefined;
    const controller = new AbortController();
    fetchOriginals(copy, token, controller.signal)
      .then(originals => {
        if (controller.signal.aborted) return;
        setItems(originals.map(({ file, altText }) => ({ key: nextItemId++, file, previewUrl: URL.createObjectURL(file), altText })));
        setCopying(false);
      })
      .catch(err => {
        if (controller.signal.aborted) return;
        setError(`${err.message || 'The images couldn’t be fetched'}. Add them again, or go back and retry.`);
        setCopying(false);
      });
    return () => controller.abort();
    // Once: a renewed token doesn't change what's fetched.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [copy]);

  // Preview URLs hold the file in memory until revoked; the latest list is revoked when the page closes.
  useEffect(() => { itemsRef.current = items; }, [items]);
  useEffect(() => () => itemsRef.current.forEach(item => URL.revokeObjectURL(item.previewUrl)), []);

  // Whether this page is still open when an upload finishes: it carries on if the person goes elsewhere.
  useEffect(() => {
    openRef.current = true;
    return () => { openRef.current = false; };
  }, []);

  // Leaves the confirmation up for a moment, then opens the post, unless the person has gone elsewhere by then.
  useEffect(() => {
    if (!published) return undefined;
    const timer = setTimeout(() => navigate(published), PUBLISHED_PAUSE_MS);
    return () => clearTimeout(timer);
  }, [published, navigate]);

  const current = items[Math.min(selected, items.length - 1)];
  const room = limits.maxImagesPerPost - items.length;

  // While there's a draft to lose, leaving asks first. Publishing carries on after leaving for another page here, but
  // not after leaving the site.
  const hasDraft = !published && (items.length > 0 || tags.length > 0 || Boolean(caption.trim() || contentWarning.trim()));
  const blocker = useBlocker(({ currentLocation, nextLocation }) => hasDraft && !submitting && currentLocation.pathname !== nextLocation.pathname);
  useEffect(() => {
    if (!hasDraft) return undefined;
    const ask = event => event.preventDefault();
    window.addEventListener('beforeunload', ask);
    return () => window.removeEventListener('beforeunload', ask);
  }, [hasDraft]);

  // Back to where the person was, or home when this page was the first.
  function discard() {
    if (location.key === 'default') navigate('/');
    else navigate(-1);
  }

  function addFiles(fileList) {
    const given = Array.from(fileList || []);
    if (fileInputRef.current) fileInputRef.current.value = '';
    if (given.length === 0) return;

    const problems = [];
    const files = given.filter(mayBeImage);
    const others = given.filter(f => !files.includes(f));
    if (others.length) problems.push(`Not added: ${others.map(f => f.name).join(', ')}. Images can be ${IMAGE_FORMATS}.`);
    const tooLarge = files.filter(f => f.size > limits.maxFileBytes);
    if (tooLarge.length) {
      problems.push(`${tooLarge.map(f => f.name).join(', ')} ${tooLarge.length === 1 ? 'is' : 'are'} over the ${formatUploadLimit(limits.maxFileBytes)} limit.`);
    }

    const fitting = files.filter(f => f.size <= limits.maxFileBytes);
    const accepted = fitting.slice(0, Math.max(0, room));
    if (fitting.length > accepted.length) {
      problems.push(`A post can hold ${limits.maxImagesPerPost} images, so ${fitting.length - accepted.length} ${fitting.length - accepted.length === 1 ? 'was' : 'were'} left out.`);
    }

    setError(problems.join(' '));
    if (accepted.length === 0) return;

    const added = accepted.map(file => ({ key: nextItemId++, file, previewUrl: URL.createObjectURL(file), altText: '' }));
    setItems(prev => [...prev, ...added]);
    setSelected(items.length);
  }

  function removeItem(index) {
    URL.revokeObjectURL(items[index].previewUrl);
    setItems(prev => prev.filter((_, i) => i !== index));
    setSelected(s => (s > index || s === items.length - 1 ? Math.max(0, s - 1) : s));
    setError('');
  }

  function moveItem(from, to) {
    if (to < 0 || to >= items.length || from === to) return;
    setItems(prev => {
      const next = [...prev];
      const [moved] = next.splice(from, 1);
      next.splice(to, 0, moved);
      return next;
    });
    setSelected(to);
  }

  function setAltText(value) {
    setItems(prev => prev.map((item, i) => (i === selected ? { ...item, altText: value } : item)));
  }

  async function handlePublish() {
    if (items.length === 0) { setError('Please select at least one image.'); return; }

    setError('');
    setEarlierPost('');
    setSubmitting(true);

    submission.current ??= { key: newSubmissionKey(), drafts: new Set() };
    const { key: submissionKey, drafts } = submission.current;
    const draft = JSON.stringify([
      caption.trim(), visibility, sensitive, contentWarning.trim(), license, tags, items.map(item => [item.key, item.altText.trim()]),
    ]);
    const firstTry = !drafts.has(draft);
    drafts.add(draft);

    const formData = new FormData();
    formData.append('caption', caption.trim());
    formData.append('visibility', visibility);
    formData.append('sensitive', String(sensitive || contentWarning.trim().length > 0));
    if (contentWarning.trim()) formData.append('contentWarning', contentWarning.trim());
    formData.append('license', license);
    tags.forEach(tag => formData.append('tags', tag));
    items.forEach(item => {
      formData.append('files', item.file);
      formData.append('altTexts', item.altText.trim());
    });

    try {
      const { data: payload, headers } = await send('/images', {
        method: 'POST',
        token,
        headers: { 'Idempotency-Key': submissionKey },
        body: formData,
      });

      const postPage = `/photo/${payload.id}`;
      // An earlier try made the post, and may have sent something else. The form keeps what's in it now.
      if (headers.get('Idempotency-Replayed') === 'true' && drafts.size > 1) {
        submission.current = null;
        if (openRef.current) setEarlierPost(postPage);
        else showToast({ text: 'An earlier try had already published your post, without your latest changes', to: postPage });
        return;
      }

      const text = 'Published to your gallery';
      if (openRef.current) {
        setPublished(postPage);
        showToast({ text, ms: PUBLISHED_PAUSE_MS });
      } else {
        showToast({ text, to: postPage });
      }
    } catch (err) {
      // Refused, so this try made nothing. With no answer, or a server error, it may have been published all the same.
      if (firstTry && err.status >= 400 && err.status < 500) drafts.delete(draft);
      let message = err.message || 'Upload failed';
      if (err.status === 413) message = 'These images are too large to send together. Try fewer or smaller images.';
      if (err.status === 410) {
        submission.current = null;
        message = 'An earlier try published this, and it has since been deleted. Publish again to post it anew.';
      }
      if (openRef.current) setError(message);
      else showToast({ text: `Your post couldn’t be published: ${message}`, failed: true });
    } finally {
      setSubmitting(false);
    }
  }

  const canPublish = items.length > 0 && !copying && !submitting && !published;

  return (
    <main>
      <header className="topbar">
        <h1 className="topbar__title">New work</h1>
        <div className="topbar__actions">
          <button
            className="btn btn--ghost"
            type="button"
            disabled={submitting || Boolean(published)}
            onClick={discard}
          >
            Discard
          </button>
          <button
            className="btn btn--primary"
            type="button"
            disabled={!canPublish}
            onClick={handlePublish}
          >
            {submitting ? 'Publishing…' : published ? 'Published' : 'Publish'}
          </button>
        </div>
      </header>

      <div className="upload-wrap">
        {error && <div className="auth-error" role="alert" style={{ marginBottom: '16px' }}>{error}</div>}
        {earlierPost && (
          <div className="auth-error" role="alert">
            An earlier try had already published this post, so your latest changes may not be in it.{' '}
            <Link to={earlierPost} target="_blank">View that post</Link>, or publish again to post this version as well.
          </div>
        )}

        <div className="upload-grid">
          {/* Left: media */}
          <div className="upload-media">
            {copying ? <p className="muted" role="status">Fetching the post’s images…</p> : items.length === 0 ? (
              <label
                className={`dropzone${isDrag ? ' is-drag' : ''}`}
                htmlFor="file-input"
                onDragEnter={() => setIsDrag(true)}
                onDragOver={e => { e.preventDefault(); setIsDrag(true); }}
                onDragLeave={() => setIsDrag(false)}
                onDrop={e => {
                  e.preventDefault();
                  setIsDrag(false);
                  addFiles(e.dataTransfer.files);
                }}
              >
                <svg aria-hidden="true"><use href="#i-image" /></svg>
                <span><strong>Drag images here</strong></span>
                <span className="muted">or <span style={{ color: 'var(--accent)', textDecoration: 'underline', textUnderlineOffset: '2px' }}>browse your files</span></span>
                <span className="field-hint">
                  {IMAGE_FORMATS} · up to {limits.maxImagesPerPost} images, {formatUploadLimit(limits.maxFileBytes)} each
                </span>
              </label>
            ) : (
              <div
                onDragOver={e => { if (dragFrom === null) e.preventDefault(); }}
                onDrop={e => {
                  if (dragFrom !== null) return;
                  e.preventDefault();
                  addFiles(e.dataTransfer.files);
                }}
              >
                <div
                  className="photo upload-preview"
                  style={{ aspectRatio: '3/2' }}
                >
                  <Preview key={current.key} item={current} alt={`Preview of image ${selected + 1}`} note="This browser can’t preview this format. It can still be published." />
                </div>
                <div className="row spread upload-file-row" style={{ marginTop: '12px' }}>
                  <span className="upload-filename">
                    {items.length > 1 && `${selected + 1} / ${items.length} · `}{current.file.name}
                  </span>
                  <button className="btn btn--ghost btn--sm" type="button" onClick={() => removeItem(selected)}>
                    Remove
                  </button>
                </div>

                <ol className="upload-strip" aria-label="Images in this post, in order">
                  {items.map((item, index) => (
                    <li
                      key={item.key}
                      className={`upload-thumb${index === selected ? ' is-selected' : ''}${dragFrom === index ? ' is-dragging' : ''}`}
                      draggable
                      onDragStart={e => { setDragFrom(index); e.dataTransfer.effectAllowed = 'move'; }}
                      onDragEnd={() => setDragFrom(null)}
                      onDragOver={e => { if (dragFrom !== null) e.preventDefault(); }}
                      onDrop={e => {
                        if (dragFrom === null) return;
                        e.preventDefault();
                        e.stopPropagation();
                        moveItem(dragFrom, index);
                        setDragFrom(null);
                      }}
                    >
                      <button
                        className="upload-thumb__pick"
                        type="button"
                        aria-label={`Image ${index + 1}${index === 0 ? ' (cover)' : ''}: ${item.file.name}`}
                        aria-current={index === selected ? 'true' : undefined}
                        onClick={() => setSelected(index)}
                      >
                        <Preview item={item} alt="" note={item.file.name} />
                        {index === 0 && items.length > 1 && <span className="upload-thumb__cover">Cover</span>}
                        {!item.altText.trim() && <span className="upload-thumb__noalt" title="No alt text yet">ALT</span>}
                      </button>
                      <div className="upload-thumb__move">
                        <button className="icon-btn" type="button" aria-label={`Move image ${index + 1} earlier`} disabled={index === 0} onClick={() => moveItem(index, index - 1)}>
                          <svg aria-hidden="true"><use href="#i-back" /></svg>
                        </button>
                        <button className="icon-btn" type="button" aria-label={`Move image ${index + 1} later`} disabled={index === items.length - 1} onClick={() => moveItem(index, index + 1)}>
                          <svg aria-hidden="true"><use href="#i-chevron" /></svg>
                        </button>
                      </div>
                    </li>
                  ))}
                  {room > 0 && (
                    <li>
                      <button className="upload-thumb__add" type="button" onClick={() => fileInputRef.current?.click()} aria-label="Add more images">
                        <svg aria-hidden="true"><use href="#i-plus" /></svg>
                        <span>{room} left</span>
                      </button>
                    </li>
                  )}
                </ol>
                {items.length > 1 && (
                  <p className="field-hint">Drag or use the arrows to reorder. The first image is the cover shown in grids.</p>
                )}
              </div>
            )}
            <input
              ref={fileInputRef}
              type="file"
              id="file-input"
              accept={IMAGE_ACCEPT}
              multiple
              className="sr-only"
              onChange={e => addFiles(e.target.files)}
            />
          </div>

          {/* Right: details */}
          <div className="stack">
            <div className="field">
              <label htmlFor="caption">Caption <span className="muted">(optional)</span></label>
              <textarea
                className="textarea"
                id="caption"
                maxLength={MAX_CAPTION_LENGTH}
                placeholder="Tell the story — where, when, and how you made it."
                value={caption}
                onChange={e => setCaption(e.target.value)}
              />
              <div className="field__foot">
                <EmojiButton inputId="caption" value={caption} onChange={setCaption} maxLength={MAX_CAPTION_LENGTH} />
                <span className="char-count">{caption.length} / {MAX_CAPTION_LENGTH}</span>
              </div>
            </div>

            {current && (
              <div className="field">
                <label htmlFor="alt-text">
                  Alt text{items.length > 1 ? ` for image ${selected + 1} of ${items.length}` : ''}
                </label>
                <input
                  className="input"
                  id="alt-text"
                  placeholder="Describe the image for accessibility"
                  maxLength={MAX_ALT_TEXT_LENGTH}
                  value={current.altText}
                  onChange={e => setAltText(e.target.value)}
                />
              </div>
            )}

            <div className="field">
              <label htmlFor="tag-input">Tags</label>
              <TagInput id="tag-input" tags={tags} onChange={setTags} />
            </div>

            <div className="field">
              <label>Who can see this</label>
              <VisibilityPicker value={visibility} onChange={setVisibility} />
            </div>

            <LicensePicker id="upload-license" value={license} onChange={setLicense} />

            <SensitivityFields
              idPrefix="upload"
              sensitive={sensitive}
              contentWarning={contentWarning}
              onSensitiveChange={setSensitive}
              onContentWarningChange={setContentWarning}
            />
          </div>
        </div>
      </div>

      {blocker.state === 'blocked' && (
        <ConfirmDialog title="Discard this post?" confirmLabel="Discard" cancelLabel="Keep editing" onConfirm={() => blocker.proceed()} onCancel={() => blocker.reset()}>
          <p>It hasn’t been published. Its images and text will be lost.</p>
        </ConfirmDialog>
      )}

      <style>{`
        .topbar__actions .btn:disabled { opacity: 0.55; cursor: default; }
        .upload-wrap { padding: 24px; max-width: 1200px; margin-inline: auto; }
        .upload-preview img { object-fit: contain; }
        .upload-nopreview {
          position: absolute;
          inset: 0;
          display: grid;
          place-items: center;
          padding: 8px;
          overflow: hidden;
          overflow-wrap: anywhere;
          text-align: center;
          font-size: 14px;
          color: var(--muted);
        }
        .upload-thumb .upload-nopreview { font-size: 10px; }
        .upload-grid {
          display: grid;
          grid-template-columns: 46% 1fr;
          gap: 32px;
          align-items: start;
        }
        .upload-media { position: sticky; top: 88px; }
        .upload-strip {
          display: flex;
          flex-wrap: wrap;
          gap: 10px;
          margin: 14px 0 6px;
          padding: 0;
          list-style: none;
        }
        .upload-thumb { display: flex; flex-direction: column; gap: 4px; width: 84px; }
        .upload-thumb.is-dragging { opacity: 0.4; }
        .upload-thumb__pick {
          position: relative;
          width: 84px;
          height: 84px;
          padding: 0;
          border: 2px solid transparent;
          border-radius: var(--radius-sm, 6px);
          overflow: hidden;
          background: var(--surface-2);
          cursor: grab;
        }
        .upload-thumb.is-selected .upload-thumb__pick { border-color: var(--accent); }
        .upload-thumb__pick img { width: 100%; height: 100%; object-fit: cover; display: block; }
        .upload-thumb__cover,
        .upload-thumb__noalt {
          position: absolute;
          left: 4px;
          padding: 1px 6px;
          border-radius: 999px;
          background: rgba(0, 0, 0, 0.65);
          color: var(--fg);
          font-family: var(--font-mono);
          font-size: 10px;
        }
        .upload-thumb__cover { top: 4px; }
        .upload-thumb__noalt { bottom: 4px; color: var(--warning, #f5c451); }
        .upload-thumb__move { display: flex; justify-content: space-between; }
        .upload-thumb__move .icon-btn { width: 28px; height: 28px; }
        .upload-thumb__move .icon-btn svg { width: 14px; height: 14px; }
        .upload-thumb__move .icon-btn:disabled { opacity: 0.3; }
        .upload-thumb__add {
          display: flex;
          flex-direction: column;
          align-items: center;
          justify-content: center;
          gap: 4px;
          width: 84px;
          height: 84px;
          border: 1px dashed var(--border-strong);
          border-radius: var(--radius-sm, 6px);
          background: transparent;
          color: var(--muted);
          font-size: 11px;
          cursor: pointer;
        }
        .upload-thumb__add:hover { color: var(--fg); border-color: var(--accent); }
        .upload-thumb__add svg { width: 20px; height: 20px; }
        .upload-filename {
          font-family: var(--font-mono);
          font-size: 12px;
          color: var(--muted);
          overflow: hidden;
          text-overflow: ellipsis;
          white-space: nowrap;
          flex: 1;
          min-width: 0;
        }
        @media (max-width: 880px) {
          .upload-grid { grid-template-columns: 1fr; gap: 24px; }
          .upload-media { position: static; top: auto; }
        }
      `}</style>
    </main>
  );
}

