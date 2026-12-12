import { canBoost } from '../api/boosts';

// Boosts the post to the viewer's followers. Hidden on posts that can't be boosted, unless the viewer boosted one
// before it was restricted, so they can still take the boost back.
export function BoostButton({ post, boost, size }) {
  if (!canBoost(post) && !boost.boosted) return null;
  return (
    <button
      className={`icon-btn${boost.boosted ? ' is-on' : ''}`}
      type="button"
      data-toggle="boost"
      aria-label={boost.boosted ? 'Undo boost' : 'Boost'}
      aria-pressed={boost.boosted}
      title={boost.count > 0 ? `${boost.count.toLocaleString()} ${boost.count === 1 ? 'boost' : 'boosts'}` : 'Boost'}
      onClick={boost.toggle}
    >
      <svg width={size} height={size} aria-hidden="true"><use href="#i-boost" /></svg>
    </button>
  );
}
