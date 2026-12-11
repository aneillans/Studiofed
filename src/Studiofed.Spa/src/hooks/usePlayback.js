import { useEffect, useState } from 'react';
import { useAuth } from '../contexts/AuthContext';

const REDUCED_MOTION = '(prefers-reduced-motion: reduce)';

function prefersReducedMotion() {
  return typeof window !== 'undefined' && Boolean(window.matchMedia?.(REDUCED_MOTION).matches);
}

// Whether an animated image should be moving. As on Mastodon, animations hold still until the pointer is over them
// (or keyboard focus is on them), or the viewer presses play, unless the viewer turned on "Play animated images
// automatically" in Settings. That setting is ignored when the system asks for reduced motion. `hold` keeps it still
// whatever happens, for an image hidden under a sensitive-content cover. A press only lasts for the image it was
// made on: give `key` (the image's id) where one component shows several images in turn.
//   playing – show the moving copy
//   hover   – spread onto the element that should start it on hover and focus
//   toggle  – a play/pause button's click handler
export function usePlayback(animated, { hold = false, key = null } = {}) {
  const { user } = useAuth();
  const [reduced, setReduced] = useState(prefersReducedMotion);
  const [hovered, setHovered] = useState(false);
  const [press, setPress] = useState({ key: null, playing: null });

  useEffect(() => {
    const query = window.matchMedia?.(REDUCED_MOTION);
    if (!query) return undefined;
    const onChange = () => setReduced(query.matches);
    query.addEventListener('change', onChange);
    return () => query.removeEventListener('change', onChange);
  }, []);

  const auto = Boolean(user?.autoPlayAnimations) && !reduced;
  // A press overrides the default either way: pause an autoplaying image, or play a still one.
  const pressed = press.key === key ? press.playing : null;
  const playing = Boolean(animated) && !hold && (pressed ?? (auto || hovered));

  return {
    playing,
    hover: animated ? {
      onPointerEnter: e => { if (e.pointerType === 'mouse') setHovered(true); },
      onPointerLeave: () => setHovered(false),
      onFocus: () => setHovered(true),
      onBlur: () => setHovered(false),
    } : {},
    toggle: e => {
      e?.preventDefault();
      e?.stopPropagation();
      setPress({ key, playing: !playing });
    },
  };
}
