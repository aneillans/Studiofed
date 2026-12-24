import { useCallback, useEffect, useRef, useState } from 'react';
import { useReloadOnRecovery } from './useReloadOnRecovery';

// Loads a newest-first post list a page at a time. `url` is the list address without limit or before;
// loadMore asks for the posts older than the last one shown (a boost pages by when it was boosted).
// Change `reloadKey` to start again from the top. A list in another order passes its own cursor: `cursorParam`
// names the query parameter and `cursorOf` reads it from the last item (keep the function stable).
const newestFirst = item => item.boostedUtc || item.createdUtc;

export function usePagedPosts(url, { token, pageSize = 30, reloadKey, cursorParam = 'before', cursorOf = newestFirst } = {}) {
  const [state, setState] = useState({ items: [], loading: true, loadingMore: false, error: '', hasMore: false });
  // Infinite scroll can ask again before the state says a page is on its way; this keeps it to one at a time.
  const inFlight = useRef(false);
  const recovered = useReloadOnRecovery(Boolean(state.error) && state.items.length === 0);

  const fetchPage = useCallback(async after => {
    const sep = url.includes('?') ? '&' : '?';
    const cursor = after !== null && after !== undefined ? `&${cursorParam}=${encodeURIComponent(after)}` : '';
    const res = await fetch(`${url}${sep}limit=${pageSize}${cursor}`, token ? { headers: { Authorization: `Bearer ${token}` } } : {});
    if (!res.ok) throw new Error(`API returned ${res.status}`);
    return res.json();
  }, [url, token, pageSize, cursorParam]);

  useEffect(() => {
    if (!url) return undefined;
    let mounted = true;
    setState(s => ({ ...s, loading: true, error: '' }));
    fetchPage(null)
      .then(rows => { if (mounted) setState({ items: rows, loading: false, loadingMore: false, error: '', hasMore: rows.length === pageSize }); })
      .catch(err => { if (mounted) setState({ items: [], loading: false, loadingMore: false, error: err.message || 'Failed to load', hasMore: false }); });
    return () => { mounted = false; };
  }, [url, fetchPage, pageSize, reloadKey, recovered]);

  const loadMore = useCallback(async () => {
    const last = state.items[state.items.length - 1];
    if (!last || inFlight.current) return;
    inFlight.current = true;
    setState(s => ({ ...s, loadingMore: true, error: '' }));
    try {
      const rows = await fetchPage(cursorOf(last));
      setState(s => {
        // A post boosted again can turn up twice across pages: keep the first.
        const seen = new Set(s.items.map(p => p.id));
        return { ...s, items: [...s.items, ...rows.filter(p => !seen.has(p.id))], loadingMore: false, hasMore: rows.length === pageSize };
      });
    } catch (err) {
      setState(s => ({ ...s, loadingMore: false, error: err.message || 'Failed to load more' }));
    } finally {
      inFlight.current = false;
    }
  }, [state.items, fetchPage, pageSize, cursorOf]);

  // Lets a page drop or change items it holds (a deleted post, say).
  const setItems = useCallback(update => setState(s => ({ ...s, items: typeof update === 'function' ? update(s.items) : update })), []);

  return { ...state, loadMore, setItems };
}
