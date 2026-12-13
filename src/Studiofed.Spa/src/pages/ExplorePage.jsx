import { useEffect, useState } from 'react';
import { Link, useSearchParams, useNavigate } from 'react-router-dom';
import { getAuthBase } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { GalleryWall } from '../components/GalleryWall';
import { matchesSearch, searchTarget } from '../utils/search';
import { LoadMore } from '../components/LoadMore';
import { usePagedPosts } from '../hooks/usePagedPosts';

export function ExplorePage() {
  const { name: siteName } = useBranding();
  const [search, setSearch] = useState('');
  const [searchParams, setSearchParams] = useSearchParams();
  const tag = searchParams.get('tag') || '';
  // "This server" is public posts from here; "Federated" adds public posts from other servers that this server
  // knows of: from accounts people here follow, and those relays bring.
  const federated = searchParams.get('scope') === 'federated';
  const list = federated ? 'timelines/federated' : 'images';
  const paged = usePagedPosts(`${getAuthBase()}/${list}${tag ? `?tag=${encodeURIComponent(tag)}` : ''}`, { pageSize: 30 });
  // Changing the tag keeps the scope, and the other way round.
  const show = next => {
    const params = { ...(federated ? { scope: 'federated' } : {}), ...(tag ? { tag } : {}), ...next };
    setSearchParams(Object.fromEntries(Object.entries(params).filter(([, v]) => v)));
  };
  const { items: images, loading, error } = paged;

  // The filter row: the most used tags lately.
  const [trending, setTrending] = useState([]);
  useEffect(() => {
    let mounted = true;
    fetch(`${getAuthBase()}/tags/trending?limit=8`)
      .then(res => (res.ok ? res.json() : []))
      .then(rows => { if (mounted) setTrending(rows); })
      .catch(() => {});
    return () => { mounted = false; };
  }, []);

  const filtered = images.filter(img => matchesSearch(img, search));
  const navigate = useNavigate();
  function onSearchKey(e) {
    const target = e.key === 'Enter' ? searchTarget(search) : null;
    if (target) {
      setSearch('');
      navigate(target);
    }
  }

  return (
    <main>
      {/* Topbar */}
      <header className="topbar">
        <h1 className="topbar__title">Explore</h1>
        <div className="search">
          <svg aria-hidden="true"><use href="#i-search" /></svg>
          <input
            type="search"
            data-search
            placeholder="Search the wall, #tags or @people"
            aria-label="Search the wall, #tags or @people"
            value={search}
            onChange={e => setSearch(e.target.value)}
            onKeyDown={onSearchKey}
          />
        </div>
      </header>

      {/* Filter row */}
      <div className="explore-filters" role="group" aria-label="Filter images">
        <button className={`chip${federated ? '' : ' is-on'}`} type="button" aria-pressed={!federated} onClick={() => show({ scope: '' })}>
          This server
        </button>
        <button className={`chip${federated ? ' is-on' : ''}`} type="button" aria-pressed={federated} onClick={() => show({ scope: 'federated' })}>
          Federated
        </button>
        <span className="explore-filters__sep" aria-hidden="true" />
        <button className={`chip${tag ? '' : ' is-on'}`} type="button" aria-pressed={!tag} onClick={() => show({ tag: '' })}>
          All
        </button>
        {/* A tag opened from a link may not be trending: show it first, with a way out. */}
        {tag && !trending.some(t => t.tag === tag) && (
          <button className="chip chip--tag is-on" type="button" aria-label={`Clear #${tag}`} onClick={() => show({ tag: '' })}>
            #{tag} ×
          </button>
        )}
        {trending.map(({ tag: name }) => (
          <button key={name} className={`chip chip--tag${tag === name ? ' is-on' : ''}`} type="button" aria-pressed={tag === name} onClick={() => show({ tag: name })}>
            #{name}
          </button>
        ))}
      </div>

      <div className="explore-body">
        {tag ? (
          <div className="explore-head-block stack reveal">
            <p className="eyebrow">Tag</p>
            <h2 className="explore-heading">#{tag}</h2>
            {!loading && !error && (
              <p className="muted">
                {filtered.length} {filtered.length === 1 ? 'image' : 'images'}
                {' · '}
                <Link to={federated ? '/explore?scope=federated' : '/explore'} style={{ color: 'var(--accent)' }}>All images</Link>
              </p>
            )}
          </div>
        ) : (
          <div className="explore-head-block stack reveal">
            <p className="eyebrow">{federated ? 'From across the fediverse' : `${siteName} — this week`}</p>
            <h2 className="explore-heading">Worth slowing down&nbsp;for.</h2>
          </div>
        )}

        {loading && (
          <div style={{ padding: '40px', textAlign: 'center', color: 'var(--muted)' }}>
            Loading…
          </div>
        )}
        {error && <div className="auth-error">{error}</div>}

        {!loading && filtered.length > 0 && <GalleryWall posts={filtered} showAuthor />}
        {!loading && <LoadMore paged={paged} />}

        {!loading && filtered.length === 0 && !error && (
          <div style={{ padding: '40px', textAlign: 'center', color: 'var(--muted)' }}>
            {tag ? (
              <>
                No public images tagged #{tag}.{' '}
                <Link to={federated ? '/explore?scope=federated' : '/explore'} style={{ color: 'var(--accent)' }}>See all images.</Link>
              </>
            ) : federated ? (
              <>Nothing from other servers yet. Posts arrive as people here follow accounts elsewhere, and from relays.</>
            ) : (
              <>
                Nothing to explore yet.{' '}
                <Link to="/upload" style={{ color: 'var(--accent)' }}>Be the first to publish.</Link>
              </>
            )}
          </div>
        )}
      </div>

      <style>{`
        .explore-body { padding: 22px 24px 40px; }
        .explore-head-block { margin: 26px 0 18px; }
        .explore-heading {
          font-family: var(--font-display);
          font-size: 34px;
          line-height: 1.1;
          letter-spacing: -0.01em;
          margin: 6px 0 0;
        }
        .explore-filters {
          display: flex;
          flex-wrap: nowrap;
          gap: 8px;
          overflow-x: auto;
          padding: 4px 24px 14px;
          border-bottom: 1px solid var(--border);
          scrollbar-width: none;
          -webkit-overflow-scrolling: touch;
        }
        .explore-filters::-webkit-scrollbar { display: none; }
        .explore-filters > .chip { flex: 0 0 auto; }
        .explore-filters__sep { flex: 0 0 1px; align-self: stretch; margin: 4px 4px; background: var(--border); }
        @media (max-width: 640px) {
          .explore-body { padding: 16px 16px 32px; }
          .explore-filters { padding: 4px 16px 14px; }
          .explore-heading { font-size: 28px; }
        }
      `}</style>
    </main>
  );
}

