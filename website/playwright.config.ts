import { defineConfig, devices } from "@playwright/test";

/**
 * Playwright and axe against the built docs site (spec 0004, "Tests"). Build first:
 *   pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e
 * The web server builds nothing; it serves website/dist with `astro preview`.
 * Chromium only for now; Firefox and WebKit arrive with feature 89.
 */
export default defineConfig({
  testDir: "./tests",
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: "http://localhost:3200",
    viewport: { width: 1280, height: 800 },
    trace: "retain-on-failure",
  },
  projects: [
    {
      name: "chromium",
      use: {
        ...devices["Desktop Chrome"],
        viewport: { width: 1280, height: 800 },
      },
    },
  ],
  webServer: {
    command: "pnpm exec astro preview --port 3200",
    url: "http://localhost:3200/docs/",
    reuseExistingServer: !process.env.CI,
  },
});
