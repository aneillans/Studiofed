// Marks a post holding several images, over its cover in grids and the feed.
export function ImageCount({ count }) {
  return (
    <span className="image-count" title={`${count} images`}>
      <svg aria-hidden="true"><use href="#i-layers" /></svg>
      <span>{count}</span>
      <span className="sr-only"> images</span>
    </span>
  );
}
