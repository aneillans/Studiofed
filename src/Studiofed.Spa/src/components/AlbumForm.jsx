import { useState } from 'react';
import { FormMessage } from './FormMessage';

const TITLE_MAX = 50;
const DESCRIPTION_MAX = 500;

// Making or changing an album. The kind is chosen when it's made: by hand, or every post with all of some tags.
export function AlbumForm({ album, onSubmit, onCancel, submitLabel = 'Save' }) {
  const [form, setForm] = useState({
    title: album?.title || '',
    description: album?.description || '',
    kind: album?.kind || 'manual',
    tags: (album?.tags || []).map(t => `#${t}`).join(' '),
  });
  const [state, setState] = useState({ busy: false, error: '' });
  const set = key => e => setForm(f => ({ ...f, [key]: e.target.value }));

  async function submit(e) {
    e.preventDefault();
    setState({ busy: true, error: '' });
    try {
      await onSubmit({
        title: form.title,
        description: form.description,
        kind: form.kind,
        tags: form.kind === 'tags' ? form.tags.split(/[\s,]+/).filter(Boolean) : null,
      });
      setState({ busy: false, error: '' });
    } catch (err) {
      setState({ busy: false, error: err.message });
    }
  }

  return (
    <form className="album-form stack stack--md" onSubmit={submit}>
      <FormMessage error={state.error} />
      <div className="field">
        <label htmlFor="album-title">Title</label>
        <input id="album-title" className="input" required maxLength={TITLE_MAX} value={form.title} onChange={set('title')} />
      </div>
      <div className="field">
        <label htmlFor="album-description">Description</label>
        <textarea id="album-description" className="input" rows={3} maxLength={DESCRIPTION_MAX} value={form.description} onChange={set('description')} />
      </div>
      {!album && (
        <fieldset className="album-form__kind">
          <legend>What goes in it</legend>
          <label className="admin-check">
            <input type="radio" name="album-kind" value="manual" checked={form.kind === 'manual'} onChange={set('kind')} />
            Posts I choose
          </label>
          <label className="admin-check">
            <input type="radio" name="album-kind" value="tags" checked={form.kind === 'tags'} onChange={set('kind')} />
            Every post of mine with these tags
          </label>
        </fieldset>
      )}
      {form.kind === 'tags' && (
        <div className="field">
          <label htmlFor="album-tags">Tags (a post needs all of them)</label>
          <input id="album-tags" className="input" required placeholder="#street #night" value={form.tags} onChange={set('tags')} />
        </div>
      )}
      <div className="row">
        <button className="btn btn--primary" type="submit" disabled={state.busy}>{state.busy ? 'Saving…' : submitLabel}</button>
        {onCancel && <button className="btn" type="button" onClick={onCancel} disabled={state.busy}>Cancel</button>}
      </div>
    </form>
  );
}
