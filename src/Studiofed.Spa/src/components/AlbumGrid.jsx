import { Link } from 'react-router-dom';
import { isRestrictedVisibility } from '../contexts/AuthContext';
import { albumPath } from '../api/albums';
import { MediaImage } from './MediaImage';
import { SensitiveCover } from './SensitiveCover';

function describe(album) {
  const count = `${album.postCount} ${album.postCount === 1 ? 'post' : 'posts'}`;
  return album.kind === 'tags' ? `${count} · ${album.tags.map(t => `#${t}`).join(' ')}` : count;
}

// An account's albums as cards: the first post the viewer can see, the title and how many posts there are.
export function AlbumGrid({ albums, token = '' }) {
  return (
    <div className="album-grid">
      {albums.map(album => (
        <Link key={album.id} className="album-card" to={albumPath(album)}>
          <div className="album-card__cover photo photo--mono">
            {album.cover && (
              <SensitiveCover post={album.cover} interactive={false}>
                <MediaImage
                  url={album.cover.mediaUrl}
                  blurHash={album.cover.blurHash}
                  alt=""
                  restricted={isRestrictedVisibility(album.cover.visibility)}
                  token={token}
                  loading="lazy"
                  sizes="(max-width: 640px) 50vw, 300px"
                  width={480}
                />
              </SensitiveCover>
            )}
          </div>
          <strong className="album-card__title">{album.title}</strong>
          <span className="muted album-card__meta">{describe(album)}</span>
        </Link>
      ))}
    </div>
  );
}
