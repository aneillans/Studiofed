import { defineConfig, devices } from '@playwright/test';

// Runs the built app (npm run build first) in Chromium, with the API answered by the tests: see fixtures.mjs there.
const PORT = 4173;

export default defineConfig({
  testDir: '../../tests/Studiofed.Spa.Tests/browser',
  outputDir: './test-results',
  fullyParallel: true,
  forbidOnly: Boolean(process.env.CI),
  reporter: 'list',
  use: {
    ...devices['Desktop Chrome'],
    baseURL: `http://localhost:${PORT}`,
    // So nothing is looked at halfway through fading in.
    contextOptions: { reducedMotion: 'reduce' },
    trace: 'retain-on-failure',
  },
  webServer: {
    command: `npx vite preview --port ${PORT} --strictPort`,
    url: `http://localhost:${PORT}`,
    reuseExistingServer: false,
  },
});
