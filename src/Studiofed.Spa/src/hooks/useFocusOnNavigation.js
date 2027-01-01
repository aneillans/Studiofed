import { useEffect, useRef } from 'react';

// While a page's script loads, React keeps the one before it in the document, hidden.
const shown = element => element.checkVisibility?.() ?? true;
const find = selector => [...document.querySelectorAll(selector)].find(shown);

// Moves focus to a page's heading when another page opens, as a browser does on loading one: a screen reader then reads
// where it is, and Tab carries on from there. A heading that's still to load gets it when it comes, unless the person
// has moved on. Focus on something in the page that's still there (a link to the next photo, say) is left alone.
export function useFocusOnNavigation(pathname) {
  const previous = useRef(pathname);

  useEffect(() => {
    if (previous.current === pathname) return undefined;
    previous.current = pathname;
    const inPage = document.activeElement?.closest('main');
    if (inPage && shown(inPage)) return undefined;

    let placed = null;
    function place() {
      const found = find('main h1') ?? find('main');
      if (!found || found === placed) return;
      found.tabIndex = -1;
      found.focus({ preventScroll: true });
      placed = found;
    }

    place();
    if (placed?.matches('h1')) return undefined;
    const observer = new MutationObserver(() => {
      const at = document.activeElement;
      if (at === placed || at === document.body) place();
      if (placed?.matches('h1') || (at !== placed && at !== document.body)) observer.disconnect();
    });
    observer.observe(document.body, { childList: true, subtree: true });
    return () => observer.disconnect();
  }, [pathname]);
}
