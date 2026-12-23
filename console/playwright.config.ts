import { defineConfig, devices } from "@playwright/test";

/**
 * Playwright and axe against the built export (spec 0003, "Tests"). Build first:
 *   pnpm --filter @orvano/console build && pnpm --filter @orvano/console test:e2e
 * The web server builds nothing; it serves console/out at /console with the host's rules.
 * `test:e2e` runs Chromium; `test:e2e:all` runs Firefox and WebKit too, as CI does (spec 0098). axe scans on Chromium
 * only (`tests/axe.ts`).
 */
export default defineConfig({
  testDir: "./tests",
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: "http://localhost:3100/console/",
    trace: "retain-on-failure",
    // Dates read the same on every machine (spec 0074, AC-26): one zone and one locale.
    timezoneId: "UTC",
    locale: "en-US",
  },
  projects: [
    { name: "chromium", use: { ...devices["Desktop Chrome"] } },
    { name: "firefox", use: { ...devices["Desktop Firefox"] } },
    { name: "webkit", use: { ...devices["Desktop Safari"] } },
  ],
  webServer: {
    command: "node scripts/serve-export.mjs --port 3100",
    url: "http://localhost:3100/console/",
    reuseExistingServer: !process.env.CI,
  },
});
