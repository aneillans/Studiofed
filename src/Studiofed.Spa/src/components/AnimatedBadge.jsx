// Marks an animated image. With onToggle (on the photo page) it's the play/pause button; in grids and the feed,
// where the image is a link, it's only a label and hovering plays the animation.
export function AnimatedBadge({ playing, onToggle }) {
  if (!onToggle) {
    return <span className="gif-badge" aria-hidden="true">GIF</span>;
  }

  return (
    <button
      type="button"
      className={`gif-badge gif-badge--button${playing ? ' is-playing' : ''}`}
      aria-pressed={playing}
      aria-label={playing ? 'Pause animation' : 'Play animation'}
      onClick={onToggle}
    >
      <svg aria-hidden="true"><use href={playing ? '#i-pause' : '#i-play'} /></svg>
      GIF
    </button>
  );
}
