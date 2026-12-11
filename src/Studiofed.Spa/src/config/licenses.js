// Photo licences, matching the API's codes (PhotoLicenses). label is what the watermark says. The order is Pixelfed's.
export const LICENSES = [
  { code: 'all-rights-reserved', label: '© All rights reserved', name: 'All Rights Reserved', hint: 'Nobody may reuse the photo without asking.' },
  { code: 'public-domain', label: 'Public domain', name: 'Public Domain Work', hint: 'Already free of known copyright.' },
  { code: 'cc0', label: 'CC0 1.0', name: 'Public Domain Dedication (CC0)', hint: 'You give up your rights: anyone may use it, for anything.' },
  { code: 'cc-by', label: 'CC BY 4.0', name: 'Attribution', hint: 'Any use, with credit.' },
  { code: 'cc-by-sa', label: 'CC BY-SA 4.0', name: 'Attribution-ShareAlike', hint: 'Any use, with credit, shared under the same terms.' },
  { code: 'cc-by-nc', label: 'CC BY-NC 4.0', name: 'Attribution-NonCommercial', hint: 'Non-commercial use, with credit.' },
  { code: 'cc-by-nc-sa', label: 'CC BY-NC-SA 4.0', name: 'Attribution-NonCommercial-ShareAlike', hint: 'Non-commercial use, with credit, under the same terms.' },
  { code: 'cc-by-nd', label: 'CC BY-ND 4.0', name: 'Attribution-NoDerivs', hint: 'Any use, with credit, unchanged.' },
  { code: 'cc-by-nc-nd', label: 'CC BY-NC-ND 4.0', name: 'Attribution-NonCommercial-NoDerivs', hint: 'Non-commercial use, with credit, unchanged.' },
];

export const DEFAULT_LICENSE = 'all-rights-reserved';
