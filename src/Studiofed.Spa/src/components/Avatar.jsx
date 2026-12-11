import { resolveMediaUrl } from '../contexts/AuthContext';
import { AVATAR_DECORATOR_CLASSES, getDecoratorClassBySeed } from '../config/photoPresentation';

// Avatars here show at 56px or less, so a picture from this server is asked for as its 200px copy. Other servers'
// pictures are left as they are.
export function smallAvatarUrl(src) {
  if (!src || !/^\/api\/users\/[^/]+\/avatar(\?|$)/.test(src)) return src;
  return `${src}${src.includes('?') ? '&' : '?'}size=small`;
}

// A person's uploaded picture, or a placeholder coloured from their username (grey when there's no one).
// Decorative: it always sits next to the username, so it carries no alt text of its own.
export function Avatar({ username, src, size }) {
  const className = `avatar${size ? ` avatar--${size}` : ''}`;
  if (src) return <img className={className} src={resolveMediaUrl(smallAvatarUrl(src))} alt="" loading="lazy" decoding="async" referrerPolicy="no-referrer" />;
  const mood = username ? getDecoratorClassBySeed(username, AVATAR_DECORATOR_CLASSES) : 'photo--mono';
  return <span className={`${className} ${mood}`} aria-hidden="true" />;
}
