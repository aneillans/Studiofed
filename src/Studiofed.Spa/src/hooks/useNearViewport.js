import { useEffect, useState } from 'react';

// The nearest ancestor that scrolls (the app scrolls inside its main column, not the window), or null for the
// viewport. Watching against it is what makes a margin mean "this far below what's on screen".
export function scrollParent(element) {
  for (let node = element?.parentElement; node && node !== document.body; node = node.parentElement) {
    if (/(auto|scroll|overlay)/.test(getComputedStyle(node).overflowY)) return node;
  }
  return null;
}

function isNear(element, root, margin) {
  const box = element.getBoundingClientRect();
  const area = root ? root.getBoundingClientRect() : { top: 0, bottom: window.innerHeight };
  return box.bottom >= area.top - margin && box.top <= area.bottom + margin;
}

// Calls onNear whenever the element comes within `margin` pixels (above or below) of the visible part of its
// scrolling container. Each sighting is checked again a frame later: layouts that settle after their first paint
// (a masonry wall measuring its width) can briefly put the element on screen when it isn't.
export function observeNear(element, onNear, margin) {
  if (!element || typeof IntersectionObserver === 'undefined') {
    onNear();
    return () => {};
  }
  const root = scrollParent(element);
  let frame = 0;
  const observer = new IntersectionObserver(entries => {
    if (!entries.some(e => e.isIntersecting)) return;
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(() => {
      if (isNear(element, root, margin)) onNear();
    });
  }, { root, rootMargin: `${margin}px 0px` });
  observer.observe(element);
  return () => {
    cancelAnimationFrame(frame);
    observer.disconnect();
  };
}

// True once the element is within `margin` pixels of what's on screen, and stays true. Without
// IntersectionObserver it's true at once, so nothing is held back.
export function useNearViewport(element, { margin = 600, enabled = true } = {}) {
  const [near, setNear] = useState(() => typeof IntersectionObserver === 'undefined');

  useEffect(() => {
    if (!enabled || near || !element) return undefined;
    return observeNear(element, () => setNear(true), margin);
  }, [element, margin, enabled, near]);

  return near;
}
