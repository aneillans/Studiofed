import { useEffect, useRef } from 'react';
import { observeNear } from '../hooks/useNearViewport';

// The end of a paged list. Older posts load on their own as it scrolls near (a screen or so before the bottom, so
// they're usually in place by the time anyone gets there); the button is there for keyboards, and to try again after
// an error.
export function LoadMore({ paged }) {
  const sentinel = useRef(null);
  const { hasMore, loadingMore, error, loadMore } = paged;

  useEffect(() => {
    if (!hasMore || error || loadingMore) return undefined;
    return observeNear(sentinel.current, loadMore, 800);
  }, [hasMore, error, loadingMore, loadMore]);

  if (!hasMore) return null;
  return (
    <div className="load-more" ref={sentinel}>
      <button className="btn" type="button" disabled={loadingMore} onClick={loadMore}>
        {loadingMore ? 'Loading…' : error ? 'Try again' : 'Load more'}
      </button>
    </div>
  );
}
