import { defineConfig, devices } from '@playwright/test';
import { baseURL } from './e2e/paths';

// The end-to-end smoke test. Global setup builds the app, seeds a fresh LocalDB database and starts the API
// on 127.0.0.1:5081; its teardown stops the API and drops the database. See docs/web.md.
export default defineConfig({
  testDir: './e2e',
  globalSetup: './e2e/global-setup.ts',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  // The build in global setup does not count against this; one test walks the whole loop.
  timeout: 120_000,
  expect: { timeout: 10_000 },
  reporter: [['list']],
  outputDir: './e2e/.out/test-results',
  use: {
    baseURL,
    trace: 'retain-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
});
