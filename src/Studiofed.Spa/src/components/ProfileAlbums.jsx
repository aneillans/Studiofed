import { useEffect, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { albumPath, createAlbum, listAlbums } from '../api/albums';
import { AlbumForm } from './AlbumForm';
import { AlbumGrid } from './AlbumGrid';
import { FormMessage } from './FormMessage';

// An account's albums, with "New album" for its owner.
export function ProfileAlbums({ username, token, isSelf }) {
  const navigate = useNavigate();
  const [state, setState] = useState({ loading: true, albums: [], error: '' });
  const [creating, setCreating] = useState(false);

  useEffect(() => {
    let mounted = true;
    listAlbums(token, username)
      .then(albums => { if (mounted) setState({ loading: false, albums, error: '' }); })
      .catch(err => { if (mounted) setState({ loading: false, albums: [], error: err.message }); });
    return () => { mounted = false; };
  }, [token, username]);

  async function create(album) {
    const made = await createAlbum(token, album);
    navigate(albumPath(made));
  }

  return (
    <div className="stack stack--md">
      {isSelf && !creating && (
        <div className="row">
          <button className="btn" type="button" onClick={() => setCreating(true)}>
            <svg aria-hidden="true"><use href="#i-plus" /></svg>
            New album
          </button>
        </div>
      )}
      {creating && <AlbumForm onSubmit={create} onCancel={() => setCreating(false)} submitLabel="Create album" />}
      <FormMessage error={state.error} />
      {state.loading && <div className="profile-panel-empty">Loading…</div>}
      {!state.loading && !state.error && state.albums.length === 0 && (
        <div className="profile-panel-empty">{isSelf ? 'No albums yet.' : 'No albums to show.'}</div>
      )}
      {state.albums.length > 0 && <AlbumGrid albums={state.albums} token={token} />}
    </div>
  );
}
