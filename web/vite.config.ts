/// <reference types="vitest/config" />
import { defineConfig } from 'vite';
import { configDefaults } from 'vitest/config';
import react from '@vitejs/plugin-react';

const api = 'http://127.0.0.1:5080';

export default defineConfig({
  plugins: [react()],
  build: {
    // The CSP is default-src 'self', so no data: URIs; every asset is a file.
    assetsInlineLimit: 0,
    cssCodeSplit: false,
  },
  server: {
    proxy: {
      '/graphql': api,
      '/api': api,
    },
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test/setup.ts'],
    css: false,
    // The Playwright smoke test runs with npx playwright test, not here.
    exclude: [...configDefaults.exclude, 'e2e/**'],
  },
});
