import { createContext, useContext, useEffect, useState } from 'react';
import { fetchBranding } from '../api/branding';

// The server's name is in the page's <head> (from the API's link-preview tags), so it shows before the rest loads.
export function initialSiteName() {
  return document.querySelector('meta[name="application-name"]')?.content || 'Studiofed';
}

// What the home page shows until the API says otherwise: 'default', 'custom' or 'wall'.
const FALLBACK = { name: initialSiteName(), logoUrl: null, landing: 'default', introHeadline: null, introText: null };

const BrandingContext = createContext({ ...FALLBACK, loaded: false, setBranding: () => {} });

export function BrandingProvider({ children }) {
  const [branding, setBranding] = useState(FALLBACK);
  const [loaded, setLoaded] = useState(false);

  useEffect(() => {
    let mounted = true;
    fetchBranding()
      .then(found => {
        if (!mounted) return;
        setBranding(found);
        // Without the server's <head> tags (a proxy without SSI), the start-up title still has the old name.
        const startTitle = `${FALLBACK.name} — gallery-first photography`;
        if (document.title === startTitle) document.title = `${found.name} — gallery-first photography`;
      })
      .catch(() => {})
      .finally(() => { if (mounted) setLoaded(true); });
    return () => { mounted = false; };
  }, []);

  return (
    <BrandingContext.Provider value={{ ...branding, loaded, setBranding }}>
      {children}
    </BrandingContext.Provider>
  );
}

export function useBranding() {
  return useContext(BrandingContext);
}
