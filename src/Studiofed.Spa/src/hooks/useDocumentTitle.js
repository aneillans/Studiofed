import { useEffect } from 'react';
import { useBranding } from '../contexts/BrandingContext';

// The title of a page with none of its own, as the server writes it (LinkPreviews.Render).
export const siteTitle = siteName => `${siteName} — gallery-first photography`;

// Names the page in the tab, history and bookmarks. Every page uses it, empty for the site's own title (the home page,
// or while there's nothing to name yet), which is also what a page leaves behind.
export function useDocumentTitle(title) {
  const { name } = useBranding();
  useEffect(() => {
    document.title = title ? `${title} · ${name}` : siteTitle(name);
    return () => { document.title = siteTitle(name); };
  }, [title, name]);
}
