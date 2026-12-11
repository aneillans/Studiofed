// The heart on a post. Only shown to signed-in people; everyone sees the count.
export function LikeButton({ like, size }) {
  return (
    <button
      className={`icon-btn${like.liked ? ' is-on' : ''}`}
      type="button"
      aria-label="Appreciate"
      aria-pressed={like.liked}
      onClick={like.toggle}
    >
      <svg width={size} height={size} aria-hidden="true"><use href="#i-heart" /></svg>
    </button>
  );
}
