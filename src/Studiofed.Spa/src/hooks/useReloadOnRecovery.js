import { useEffect, useRef, useState } from 'react';
import { useAuth } from '../contexts/AuthContext';

// A number that goes up when a load should be run again: it failed, and the account has since loaded after failing too,
// so the server is answering again. Loads that worked are left alone. Add it to the load's effect dependencies.
export function useReloadOnRecovery(failed) {
  const { recoveries } = useAuth();
  const [reload, setReload] = useState(0);
  // Each recovery is used once, so a load that fails for its own reasons isn't repeated for ever.
  const used = useRef(recoveries);

  useEffect(() => {
    if (!failed || used.current === recoveries) return;
    used.current = recoveries;
    setReload(n => n + 1);
  }, [failed, recoveries]);

  return reload;
}
