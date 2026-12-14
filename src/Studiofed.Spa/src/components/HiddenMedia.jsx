import { blurHashUrl } from '../utils/blurhash';

// Stands in for the images of a post from a server blocked here with "reject media": the API leaves their URLs out.
// The post's page links to the original.
export function HiddenMedia({ post }) {
  const placeholder = blurHashUrl(post.blurHash);
  return (
    <span className="media-hidden" style={placeholder ? { backgroundImage: `url(${placeholder})` } : undefined}>
      <span className="media-hidden__label">Media from {post.domain} is hidden on this server</span>
    </span>
  );
}
