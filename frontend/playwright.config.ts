import { defineConfig, devices } from '@playwright/test';

export default defineConfig({
  testDir: './e2e',
  timeout: 30_000,
  retries: 0,
  reporter: [['list'], ['html', { outputFolder: 'playwright-report', open: 'never' }]],
  use: {
    baseURL: 'http://localhost:5173',
    trace: 'retain-on-failure',
  },
  projects: [
    { name: 'chromium', use: { ...devices['Desktop Chrome'] }, testIgnore: 'demo.spec.ts' },
    // The GitHub Pages build: no backend, every call answered in the browser from sample data.
    { name: 'demo', use: { ...devices['Desktop Chrome'], baseURL: 'http://localhost:5174' }, testMatch: 'demo.spec.ts' },
  ],
  webServer: [
    {
      command: 'npm run dev',
      url: 'http://localhost:5173',
      reuseExistingServer: !process.env.CI,
      timeout: 120_000,
    },
    {
      command: 'npm run dev -- --port 5174 --strictPort --bypass-lock',
      url: 'http://localhost:5174',
      env: { VITE_DEMO_MODE: 'true' },
      reuseExistingServer: !process.env.CI,
      timeout: 120_000,
    },
  ],
});
