import { useEffect } from 'react';
import { useSearchParams } from 'react-router-dom';

// Which of a page's sections is open, from ?tab= in the address, so Back, refreshing and links work. The first is open
// without one. A tab that isn't among ids is taken out of the address, once known says the ids are final.
export function useSection(ids, known = true) {
  const [params, setParams] = useSearchParams();
  const wanted = params.get('tab');
  const found = ids.includes(wanted);
  const wrong = known && wanted !== null && !found;

  useEffect(() => {
    if (!wrong) return;
    setParams(current => {
      const next = new URLSearchParams(current);
      next.delete('tab');
      return next;
    }, { replace: true });
  }, [wrong, setParams]);

  return found ? wanted : ids[0];
}
