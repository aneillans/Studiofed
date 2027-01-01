import { useEffect, useState } from 'react';
import { addToAlbum, albumsForPost, createAlbum, removeFromAlbum } from '../api/albums';
import { FormMessage } from './FormMessage';

// On the owner's own post: tick the hand-filled albums it should be in, or start a new one with it.
export function AddToAlbum({ post, token, onClose }) {
  const [state, setState] = useState({ loading: true, albums: [], error: '' });
  const [title, setTitle] = useState('');

  useEffect(() => {
    let mounted = true;
    albumsForPost(token, post.id)
      .then(albums => { if (mounted) setState({ loading: false, albums, error: '' }); })
      .catch(err => { if (mounted) setState({ loading: false, albums: [], error: err.message }); });
    return () => { mounted = false; };
  }, [token, post.id]);

  async function toggle(album) {
    const containsPost = !album.containsPost;
    setState(s => ({ ...s, error: '', albums: s.albums.map(a => (a.id === album.id ? { ...a, containsPost } : a)) }));
    try {
      if (containsPost) await addToAlbum(token, album.id, post.id);
      else await removeFromAlbum(token, album.id, post.id);
    } catch (err) {
      setState(s => ({ ...s, error: err.message, albums: s.albums.map(a => (a.id === album.id ? { ...a, containsPost: !containsPost } : a)) }));
    }
  }

  async function create(e) {
    e.preventDefault();
    try {
      const made = await createAlbum(token, { title, kind: 'manual' });
      await addToAlbum(token, made.id, post.id);
      setState(s => ({ ...s, error: '', albums: [...s.albums, { id: made.id, title: made.title, containsPost: true }] }));
      setTitle('');
    } catch (err) {
      setState(s => ({ ...s, error: err.message }));
    }
  }

  return (
    <div className="add-to-album stack stack--sm" role="group" aria-label="Albums">
      <div className="spread">
        <strong>Albums</strong>
        <button className="btn btn--sm" type="button" onClick={onClose}>Done</button>
      </div>
      <FormMessage error={state.error} />
      {state.loading && <span className="muted">Loading…</span>}
      {!state.loading && state.albums.length === 0 && <span className="muted">No albums yet. Name one to start it with this post.</span>}
      {state.albums.map(album => (
        <label key={album.id} className="admin-check">
          <input type="checkbox" checked={album.containsPost} onChange={() => toggle(album)} />
          {album.title}
        </label>
      ))}
      <form className="row" onSubmit={create}>
        <input className="input" aria-label="New album title" placeholder="New album" maxLength={50} required value={title} onChange={e => setTitle(e.target.value)} />
        <button className="btn btn--sm" type="submit">Add</button>
      </form>
      <span className="muted add-to-album__note">Tag albums fill themselves from your tags.</span>
    </div>
  );
}
