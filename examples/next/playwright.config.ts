import { defineConfig, devices } from "@playwright/test";

import { server, serverFile } from "./tests/server";

if (server === undefined && process.env.CI) {
  throw new Error(
    `No SDK test server file at ${serverFile}. Start tools/Orvano.SdkTestServer first.`,
  );
}

/**
 * The sample against the shared SDK test server (spec 0023, AC-19). The web server builds the app with the server's
 * address and project, then starts it. The browser opens http://app.localhost:3100, which the test server's web
 * platform (http://app.localhost, any port) lets call Orvano. Chromium only, as the console.
 */
export default defineConfig({
  testDir: "./tests",
  fullyParallel: true,
  workers: process.env.CI ? 2 : undefined,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: "http://app.localhost:3100",
    trace: "retain-on-failure",
  },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"] } }],
  webServer:
    server === undefined
      ? undefined
      : {
          command: "pnpm build && pnpm start -H 127.0.0.1 -p 3100",
          url: "http://127.0.0.1:3100/about",
          env: {
            NEXT_PUBLIC_ORVANO_URL: server.url,
            NEXT_PUBLIC_ORVANO_PROJECT: server.project,
          },
          timeout: 240_000,
          reuseExistingServer: !process.env.CI,
        },
});
