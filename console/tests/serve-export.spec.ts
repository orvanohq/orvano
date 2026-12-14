import { documentTitle, notFoundPage, pages } from "../src/router/pages";

import { expect, test } from "./fixtures";

/**
 * The test server mirrors the host's /console rules (spec 0003, "HTTP surface"). Same order as the host's
 * ConsoleFilesTests. The 503 case (no index.html) is covered by the host tests only, because this server
 * always serves a built export.
 */
const security = {
  "x-content-type-options": "nosniff",
  "referrer-policy": "strict-origin-when-cross-origin",
  "x-frame-options": "DENY",
  "content-security-policy":
    "frame-ancestors 'none'; form-action 'self' https://github.com",
};

test.describe("serve-export matches the host", () => {
  test("other methods answer 405", async ({ request }) => {
    const response = await request.post("/console/");
    expect(response.status()).toBe(405);
    expect(response.headers()["allow"]).toBe("GET, HEAD");
    expect(response.headers()).toMatchObject({
      ...security,
      "cache-control": "no-cache",
    });
  });

  test("/console redirects to /console/ with 308", async ({ request }) => {
    const response = await request.get("/console", { maxRedirects: 0 });
    expect(response.status()).toBe(308);
    expect(response.headers()["location"]).toBe("/console/");
  });

  test("a page without its slash redirects with 301", async ({ request }) => {
    const response = await request.get("/console/members?x=1", {
      maxRedirects: 0,
    });
    expect(response.status()).toBe(301);
    expect(response.headers()["location"]).toBe("/console/members/?x=1");
    expect(response.headers()).toMatchObject({
      ...security,
      "cache-control": "no-cache",
    });
  });

  test("hashed assets are immutable, pages are no-cache", async ({
    request,
  }) => {
    const page = await request.get("/console/");
    expect(page.headers()).toMatchObject({
      ...security,
      "cache-control": "no-cache",
    });
    const asset = (await page.text()).match(
      /\/console\/assets\/[^"]+\.js/,
    )?.[0];
    expect(asset).toBeTruthy();
    const response = await request.get(asset!);
    expect(response.status()).toBe(200);
    expect(response.headers()["cache-control"]).toBe(
      "public, max-age=31536000, immutable",
    );
  });

  test("other files are served with their type", async ({ request }) => {
    const response = await request.get("/console/icon.svg");
    expect(response.status()).toBe(200);
    expect(response.headers()["content-type"]).toContain("image/svg+xml");
    expect(response.headers()["cache-control"]).toBe("no-cache");
  });

  // Spec 0074, AC-1: one HTML copy per page in the page list, each with its own title before JavaScript runs.
  test("every page answers 200 with its own title", async ({ request }) => {
    for (const page of Object.values(pages)) {
      const response = await request.get(`/console${page.path}`);
      expect(response.status(), page.path).toBe(200);
      expect(await response.text(), page.path).toContain(
        `<title>${documentTitle(page.title)}</title>`,
      );
    }
  });

  test("a path below a page that is no page answers 404", async ({
    request,
  }) => {
    const response = await request.get("/console/project/logs/x");
    expect(response.status()).toBe(404);
    expect(await response.text()).toContain(
      `<title>${documentTitle(notFoundPage.title)}</title>`,
    );
  });

  test("unknown paths answer 404 with the not found page", async ({
    request,
  }) => {
    const response = await request.get("/console/nope/");
    expect(response.status()).toBe(404);
    expect(await response.text()).toContain("Page not found");
    expect(response.headers()).toMatchObject({
      ...security,
      "cache-control": "no-cache",
    });
  });
});
