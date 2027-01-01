import { useCallback, useEffect, useRef, useState } from 'react';
import { send } from '../api/request';
import { useReloadOnRecovery } from './useReloadOnRecovery';

const newestFirst = item => item.boostedUtc || item.createdUtc;
const EMPTY = { items: [], loading: true, loadingMore: false, error: null, hasMore: false, failedFirst: false, next: '' };

// The query of the next page's address, which the server sends with a page that has one after it.
function nextQuery(headers) {
  const address = /<([^>]*)>;\s*rel="?next"?/.exec(headers.get('Link') || '')?.[1];
  return address ? new URL(address, window.location.href).search : '';
}

// Loads a newest-first post list a page at a time. `url` is the list's path under /api, without limit or before;
// loadMore asks for the next page: the one the server points to, or else the posts older than the last one shown (a
// boost pages by when it was boosted). A list in another order passes its own cursor for that: `cursorParam` names the
// query parameter and `cursorOf` reads it from the last item (keep the function stable).
// Another url or token is another list, and starts empty. Change `reloadKey`, or call reload, to load the same list
// again from the top, keeping what's shown until the answer comes. `error` is the ApiError of the last load, if it failed.
export function usePagedPosts(url, { token, pageSize = 30, reloadKey, cursorParam = 'before', cursorOf = newestFirst } = {}) {
  const list = `${token || ''} ${url}`;
  const [saved, setState] = useState({ ...EMPTY, list });
  // What's saved for another list isn't shown, even for the moment before this one starts loading.
  const state = saved.list === list ? saved : { ...EMPTY, list };
  // The load of the list now shown: { list, signal, busy }. Infinite scroll can ask again before the state says a page
  // is on its way, and a page asked for before a change of list, or a reload, mustn't be added after it.
  const current = useRef(null);
  const [reloads, setReloads] = useState(0);
  const recovered = useReloadOnRecovery(Boolean(state.error) && state.failedFirst);

  useEffect(() => {
    if (!url) return undefined;
    const controller = new AbortController();
    const load = { list, signal: controller.signal, busy: true };
    current.current = load;
    setState(s => ({ ...(s.list === list ? s : EMPTY), list, loading: true, loadingMore: false, error: null }));
    send(`${url}${url.includes('?') ? '&' : '?'}limit=${pageSize}`, { token, signal: load.signal })
      .then(({ data, headers }) => {
        if (load.signal.aborted) return;
        const next = nextQuery(headers);
        setState({ ...EMPTY, list, items: data, loading: false, hasMore: Boolean(next) || data.length === pageSize, next });
      })
      .catch(error => {
        if (!load.signal.aborted) setState(s => ({ ...s, loading: false, error, failedFirst: true }));
      })
      .finally(() => { load.busy = false; });
    return () => controller.abort();
  }, [url, token, list, pageSize, reloadKey, recovered, reloads]);

  const { items, next } = state;
  const loadMore = useCallback(async () => {
    const load = current.current;
    const last = items[items.length - 1];
    if (!last || !load || load.list !== list || load.busy || load.signal.aborted) return;
    load.busy = true;
    setState(s => ({ ...s, loadingMore: true, error: null, failedFirst: false }));
    try {
      const query = next || `${url.includes('?') ? `${url.slice(url.indexOf('?'))}&` : '?'}limit=${pageSize}&${cursorParam}=${encodeURIComponent(cursorOf(last))}`;
      const { data, headers } = await send(`${url.split('?')[0]}${query}`, { token, signal: load.signal });
      if (load.signal.aborted) return;
      const after = nextQuery(headers);
      setState(s => {
        // A post boosted again can turn up twice across pages: keep the first.
        const seen = new Set(s.items.map(p => p.id));
        return { ...s, items: [...s.items, ...data.filter(p => !seen.has(p.id))], loadingMore: false, hasMore: Boolean(after) || data.length === pageSize, next: after };
      });
    } catch (error) {
      if (!load.signal.aborted) setState(s => ({ ...s, loadingMore: false, error }));
    } finally {
      load.busy = false;
    }
  }, [items, next, list, url, token, pageSize, cursorParam, cursorOf]);

  const reload = useCallback(() => setReloads(n => n + 1), []);

  return { ...state, loadMore, reload };
}
