import { defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react';

export default defineConfig({
  plugins: [react()],
  // The tests live outside this folder, so Vite has to be let read them, and their packages are looked up from here.
  server: {
    fs: { allow: ['../..'] }
  },
  resolve: {
    dedupe: ['react', 'react-dom', 'react-router-dom', '@testing-library/react', 'vitest']
  },
  test: {
    environment: 'jsdom',
    dir: '../../tests/Studiofed.Spa.Tests',
    // Those in its browser folder are Playwright's.
    include: ['**/*.test.{js,jsx}'],
    setupFiles: ['../../tests/Studiofed.Spa.Tests/setup.js'],
    restoreMocks: true,
    unstubGlobals: true
  }
});
