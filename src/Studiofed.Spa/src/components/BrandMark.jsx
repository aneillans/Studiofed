import { resolveMediaUrl } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';

// The server's logo (or the built-in aperture) and its name.
export function BrandMark({ wordClassName }) {
  const { name, logoUrl } = useBranding();
  return (
    <>
      {logoUrl
        ? <img className="brand-logo" src={resolveMediaUrl(logoUrl)} alt="" />
        : <svg width="26" height="26" aria-hidden="true"><use href="#i-aperture" /></svg>}
      <span className={wordClassName}>{name}</span>
    </>
  );
}
