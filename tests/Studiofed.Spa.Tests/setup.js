import { afterEach, vi } from 'vitest';
import { cleanup } from '@testing-library/react';

afterEach(() => {
  cleanup();
  // First, as a test may have blocked storage.
  vi.restoreAllMocks();
  window.localStorage.clear();
  window.history.replaceState(null, '', '/');
});

// jsdom does no layout, so there's never a size to report.
globalThis.ResizeObserver ??= class {
  observe() {}
  disconnect() {}
};
