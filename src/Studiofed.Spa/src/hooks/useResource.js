import { useCallback, useEffect, useState } from 'react';
import { useReloadOnRecovery } from './useReloadOnRecovery';

const LOADING = { status: 'loading', data: null, error: null };

// Loads one thing for a page. key says which (and for whom): when it changes, what was there goes, and an answer still
// on its way for it is dropped. A null key waits. load gets a signal to pass to the request, and is called only when key
// changes or a reload is asked for, so key has to cover everything it uses.
// status: loading; ready; missing (the server says it isn't there: 404 or 410); or failed, which is worth trying again.
// A reload keeps what's shown, and if it fails too, adds the error.
export function useResource(key, load) {
  const [saved, setState] = useState({ ...LOADING, key });
  const state = saved.key === key ? saved : { ...LOADING, key };
  const [reloads, setReloads] = useState(0);
  const recovered = useReloadOnRecovery(Boolean(state.error) && state.status !== 'missing');

  useEffect(() => {
    if (key === null) return undefined;
    const controller = new AbortController();
    const { signal } = controller;
    load(signal)
      .then(data => { if (!signal.aborted) setState({ key, status: 'ready', data, error: null }); })
      .catch(error => {
        if (signal.aborted) return;
        const missing = error.status === 404 || error.status === 410;
        setState(s => (!missing && s.key === key && s.status === 'ready'
          ? { ...s, error }
          : { key, status: missing ? 'missing' : 'failed', data: null, error }));
      });
    return () => controller.abort();
    // load is the one that goes with key
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, reloads, recovered]);

  const reload = useCallback(() => {
    // Trying again after a failure shows that it's loading.
    setState(s => (s.status === 'failed' ? { ...LOADING, key: s.key } : s));
    setReloads(n => n + 1);
  }, []);
  const setData = useCallback(update => setState(s => (s.status === 'ready' ? { ...s, data: update(s.data) } : s)), []);

  return { ...state, reload, setData };
}
