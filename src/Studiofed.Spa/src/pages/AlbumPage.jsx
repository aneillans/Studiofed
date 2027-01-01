import { useEffect, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { isRestrictedVisibility, useAuth } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { request } from '../api/request';
import { albumPostsUrl, deleteAlbum, getAlbum, removeFromAlbum, reorderAlbum, updateAlbum } from '../api/albums';
import { usePagedPosts } from '../hooks/usePagedPosts';
import { useResource } from '../hooks/useResource';
import { GalleryWall } from '../components/GalleryWall';
import { LoadError } from '../components/LoadError';
import { LoadMore } from '../components/LoadMore';
import { AlbumForm } from '../components/AlbumForm';
import { MediaImage } from '../components/MediaImage';
import '../styles/album-page.css';

// Hand-filled albums run in the owner's order and page by position; tag albums run newest first.
const byPosition = item => item.albumPosition;

export function AlbumPage() {
  const { handle, id } = useParams();
  const { token } = useAuth();
  const { name: siteName } = useBranding();
  const navigate = useNavigate();
  const { status, data: album, error, reload, setData: setAlbum } = useResource(`${token} ${id}`, signal => getAlbum(token, id, signal));
  const [mode, setMode] = useState('view');
  const [version, setVersion] = useState(0);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const [actionError, setActionError] = useState('');

  const manual = album?.kind === 'manual';
  const paged = usePagedPosts(album ? albumPostsUrl(album.id) : null, {
    token,
    pageSize: 30,
    reloadKey: version,
    ...(manual ? { cursorParam: 'after', cursorOf: byPosition } : {}),
  });

  // The album's own address, with its owner's name as it is now.
  useEffect(() => {
    if (album && handle !== `@${album.username}`) navigate(`/@${album.username}/albums/${album.id}`, { replace: true });
  }, [album, handle, navigate]);

  useEffect(() => {
    if (!album) return undefined;
    const previous = document.title;
    document.title = `${album.title} · @${album.username} · ${siteName}`;
    return () => { document.title = previous; };
  }, [album, siteName]);

  if (status === 'loading') {
    return <main><div className="topbar"><span className="topbar__title">Album</span></div><div className="profile-panel-empty">Loading…</div></main>;
  }

  if (status === 'failed') {
    return (
      <main>
        <div className="topbar"><span className="topbar__title">Album</span></div>
        <LoadError error={error} onRetry={reload}>This album couldn’t be loaded.</LoadError>
      </main>
    );
  }

  if (!album) {
    return (
      <main>
        <div className="topbar"><span className="topbar__title">Album</span></div>
        <div className="profile-panel-empty">This album doesn’t exist, or isn’t here any more. <Link className="profile-inline-link" to="/explore">Explore</Link></div>
      </main>
    );
  }

  // The album and its posts again, after a change.
  function refresh() {
    setVersion(v => v + 1);
    reload();
  }

  async function save(changes) {
    const updated = await updateAlbum(token, album.id, changes);
    setAlbum(() => updated);
    setMode('view');
    refresh();
  }

  async function remove() {
    try {
      await deleteAlbum(token, album.id);
      navigate(`/profile?tab=albums`, { replace: true });
    } catch (err) {
      setActionError(err.message);
    }
  }

  return (
    <main>
      <div className="topbar">
        <span className="topbar__title">{album.title}</span>
      </div>

      <div className="album-page">
        <header className="album-head stack stack--sm">
          <span className="eyebrow">{manual ? 'Album' : `Album · ${album.tags.map(t => `#${t}`).join(' ')}`}</span>
          <h1 className="album-head__title">{album.title}</h1>
          <span className="muted">
            By <Link className="profile-inline-link" to={`/@${album.username}`}>@{album.username}</Link>
            {' · '}{album.postCount} {album.postCount === 1 ? 'post' : 'posts'}
          </span>
          {album.description && <p className="album-head__description">{album.description}</p>}
          {!manual && <p className="muted">Every post by @{album.username} tagged {album.tags.map(t => `#${t}`).join(' and ')} appears here.</p>}
          {album.isOwner && mode === 'view' && (
            <div className="row">
              <button className="btn btn--sm" type="button" onClick={() => setMode('edit')}>Edit</button>
              {manual && paged.items.length > 1 && <button className="btn btn--sm" type="button" onClick={() => setMode('arrange')}>Arrange</button>}
              {confirmDelete ? (
                <>
                  <button className="btn btn--sm btn--danger" type="button" onClick={remove}>Delete album</button>
                  <button className="btn btn--sm" type="button" onClick={() => setConfirmDelete(false)}>Cancel</button>
                </>
              ) : (
                <button className="btn btn--sm" type="button" onClick={() => setConfirmDelete(true)}>Delete</button>
              )}
            </div>
          )}
          {confirmDelete && <p className="muted">The album goes; its posts stay where they are.</p>}
          {actionError && <div className="auth-error">{actionError}</div>}
        </header>

        {mode === 'edit' && <AlbumForm album={album} onSubmit={save} onCancel={() => setMode('view')} />}

        {mode === 'arrange' ? (
          <ArrangeAlbum
            album={album}
            token={token}
            onDone={() => { setMode('view'); refresh(); }}
          />
        ) : (
          <section aria-label={`${album.title} posts`}>
            {paged.loading && <div className="profile-panel-empty">Loading…</div>}
            {!paged.loading && paged.error && paged.items.length === 0 && <LoadError error={paged.error} onRetry={paged.reload}>The album’s posts couldn’t be loaded.</LoadError>}
            {!paged.loading && !paged.error && paged.items.length === 0 && (
              <div className="profile-panel-empty">
                {album.isOwner && manual ? 'Nothing here yet. Open one of your posts and add it from there.' : 'Nothing to show here yet.'}
              </div>
            )}
            {paged.items.length > 0 && <GalleryWall posts={paged.items} token={token} showVisibility={album.isOwner} />}
            {!paged.loading && <LoadMore paged={paged} />}
          </section>
        )}
      </div>
    </main>
  );
}

// Reordering and removing posts in a hand-filled album: the whole album at once, saved together.
function ArrangeAlbum({ album, token, onDone }) {
  const [state, setState] = useState({ loading: true, items: [], error: '', busy: false });

  useEffect(() => {
    let mounted = true;
    async function loadAll() {
      const all = [];
      let after = null;
      for (;;) {
        const rows = await request(`${albumPostsUrl(album.id)}?limit=100${after !== null ? `&after=${after}` : ''}`, { token });
        all.push(...rows);
        if (rows.length < 100) return all;
        after = rows[rows.length - 1].albumPosition;
      }
    }
    loadAll()
      .then(items => { if (mounted) setState(s => ({ ...s, loading: false, items })); })
      .catch(err => { if (mounted) setState(s => ({ ...s, loading: false, error: err.message })); });
    return () => { mounted = false; };
  }, [album.id, token]);

  function move(index, by) {
    setState(s => {
      const items = [...s.items];
      const [item] = items.splice(index, 1);
      items.splice(index + by, 0, item);
      return { ...s, items };
    });
  }

  async function removeItem(post) {
    try {
      await removeFromAlbum(token, album.id, post.id);
      setState(s => ({ ...s, items: s.items.filter(p => p.id !== post.id) }));
    } catch (err) {
      setState(s => ({ ...s, error: err.message }));
    }
  }

  async function save() {
    setState(s => ({ ...s, busy: true, error: '' }));
    try {
      await reorderAlbum(token, album.id, state.items.map(p => p.id));
      onDone();
    } catch (err) {
      setState(s => ({ ...s, busy: false, error: err.message }));
    }
  }

  if (state.loading) return <div className="profile-panel-empty">Loading…</div>;

  return (
    <section className="stack stack--md" aria-label="Arrange album">
      {state.error && <div className="auth-error">{state.error}</div>}
      <ol className="album-arrange">
        {state.items.map((post, index) => (
          <li key={post.id} className="album-arrange__item">
            <span className="album-arrange__thumb photo">
              <MediaImage url={post.mediaUrl} blurHash={post.blurHash} alt="" restricted={isRestrictedVisibility(post.visibility)} token={token} loading="lazy" width={480} sizes="64px" />
            </span>
            <span className="album-arrange__caption">{post.caption || 'Untitled'}</span>
            <span className="row album-arrange__actions">
              <button className="btn btn--sm" type="button" disabled={index === 0} onClick={() => move(index, -1)} aria-label="Move earlier">↑</button>
              <button className="btn btn--sm" type="button" disabled={index === state.items.length - 1} onClick={() => move(index, 1)} aria-label="Move later">↓</button>
              <button className="btn btn--sm" type="button" onClick={() => removeItem(post)}>Remove</button>
            </span>
          </li>
        ))}
      </ol>
      <div className="row">
        <button className="btn btn--primary" type="button" onClick={save} disabled={state.busy}>{state.busy ? 'Saving…' : 'Save order'}</button>
        <button className="btn" type="button" onClick={onDone} disabled={state.busy}>Done</button>
      </div>
    </section>
  );
}
