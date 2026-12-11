import type { License } from './types.js';

/** The licences a post can carry, in the order Studiofed lists them. */
export const LICENSES: readonly License[] = Object.freeze([
  { code: 'all-rights-reserved', name: 'All Rights Reserved', label: '© All rights reserved', url: 'https://rightsstatements.org/vocab/InC/1.0/' },
  { code: 'public-domain', name: 'Public Domain Work', label: 'Public domain', url: 'https://creativecommons.org/publicdomain/mark/1.0/' },
  { code: 'cc0', name: 'Public Domain Dedication (CC0)', label: 'CC0 1.0', url: 'https://creativecommons.org/publicdomain/zero/1.0/' },
  { code: 'cc-by', name: 'Attribution', label: 'CC BY 4.0', url: 'https://creativecommons.org/licenses/by/4.0/' },
  { code: 'cc-by-sa', name: 'Attribution-ShareAlike', label: 'CC BY-SA 4.0', url: 'https://creativecommons.org/licenses/by-sa/4.0/' },
  { code: 'cc-by-nc', name: 'Attribution-NonCommercial', label: 'CC BY-NC 4.0', url: 'https://creativecommons.org/licenses/by-nc/4.0/' },
  { code: 'cc-by-nc-sa', name: 'Attribution-NonCommercial-ShareAlike', label: 'CC BY-NC-SA 4.0', url: 'https://creativecommons.org/licenses/by-nc-sa/4.0/' },
  { code: 'cc-by-nd', name: 'Attribution-NoDerivs', label: 'CC BY-ND 4.0', url: 'https://creativecommons.org/licenses/by-nd/4.0/' },
  { code: 'cc-by-nc-nd', name: 'Attribution-NonCommercial-NoDerivs', label: 'CC BY-NC-ND 4.0', url: 'https://creativecommons.org/licenses/by-nc-nd/4.0/' },
] as const satisfies License[]);
