import { useCallback, useEffect, useRef, useState } from 'react';
import { useAuth } from '../contexts/AuthContext';
import { request } from '../api/request';

// Calls to /api/ops, which accept an admin's bearer token, so no separate ops token is needed in the browser.
export function useOps() {
  const { token } = useAuth();
  return useCallback((path, options) => request(`/ops${path}`, { ...options, token }), [token]);
}

// Loads a list on mount (and whenever refreshKey changes) and exposes reload plus a shared error/notice channel.
// A null path loads nothing. Another path is another list: what was shown goes, and any answer still to come for it is
// dropped. Loads of the same list run one at a time, keeping what's shown; one asked for meanwhile runs afterwards, as
// the answer on its way may be from before whatever it was asked for. quiet is true when the error is from loading again
// what's already shown, which may be an automatic refresh: nothing to announce.
export function useOpsList(path, refreshKey = 0) {
  const ops = useOps();
  const [saved, setState] = useState({ path, rows: null, error: '' });
  const { rows, error, quiet = false } = saved.path === path ? saved : { rows: null, error: '' };
  const load = useRef(null);

  useEffect(() => {
    if (!path) return undefined;
    const controller = new AbortController();
    let running = false;
    let again = false;
    const run = async () => {
      if (running) {
        again = true;
        return;
      }
      running = true;
      do {
        again = false;
        try {
          const found = await ops(path, { signal: controller.signal });
          if (!controller.signal.aborted) setState({ path, rows: found, error: '' });
        } catch (err) {
          if (!controller.signal.aborted) setState(s => ({ path, rows: s.path === path ? s.rows : null, error: err.message, quiet: s.path === path && s.rows !== null }));
        }
      } while (again && !controller.signal.aborted);
      running = false;
    };
    load.current = run;
    return () => {
      controller.abort();
      load.current = null;
    };
  }, [ops, path]);

  const reload = useCallback(async () => { await load.current?.(); }, []);
  const setError = useCallback(message => setState(s => ({ path, rows: s.path === path ? s.rows : null, error: message })), [path]);

  // After the effect above, so it starts the load of the path now shown.
  useEffect(() => { reload(); }, [ops, path, refreshKey, reload]);

  return { rows, error, quiet, setError, reload };
}
