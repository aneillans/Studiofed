import { useState } from 'react';
import { useAuth } from '../contexts/AuthContext';

// What to hold back on a post (or comment) marked sensitive or put behind a content warning, following the
// viewer's settings. Signed out, Mastodon's defaults apply: both stay hidden until the viewer asks.
//   hideText  – the caption (or comment) waits behind its content warning
//   hideMedia – the images are blurred under a cover
// reveal() shows both for this item; moving to another item starts hidden again.
export function useSensitive(item) {
  const { user } = useAuth();
  const [revealedId, setRevealedId] = useState(null);
  const warning = item?.contentWarning || '';
  const sensitive = Boolean(item?.sensitive || warning);
  const revealed = item != null && revealedId === item.id;
  const collapsed = Boolean(warning) && !user?.expandContentWarnings;

  return {
    warning,
    hideText: collapsed && !revealed,
    hideMedia: !revealed && (collapsed || (sensitive && !user?.showSensitiveMedia)),
    reveal: () => setRevealedId(item?.id ?? null),
  };
}
