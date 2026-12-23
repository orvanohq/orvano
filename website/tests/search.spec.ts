import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";

import { open, themes } from "./helpers";

// Spec 0099, AC-13: the search box finds the right page. It drives the real dialog, with the index the build wrote.

/** Opens the search dialog, types a query and answers the addresses of the pages it lists, sub results left out. */
async function search(page: Page, query: string): Promise<string[]> {
  await page.getByRole("button", { name: "Search" }).click();
  const input = page.getByRole("textbox", { name: "Search" });
  await input.fill(query);
  // The message names the query it answers, so an earlier query's results are never read.
  await expect(page.locator(".pagefind-ui__message")).toContainText(
    `for ${query}`,
  );
  const links = page.locator(
    ".pagefind-ui__result-title:not(.pagefind-ui__result-nested *) > a",
  );
  await expect(links.first()).toBeVisible();
  // Each result loads on its own; until then a placeholder holds its place.
  await expect(page.locator(".pagefind-ui__loading")).toHaveCount(0);
  const hrefs = await links.evaluateAll((nodes) =>
    nodes.map((node) => new URL((node as HTMLAnchorElement).href).pathname),
  );
  return [...new Set(hrefs)].slice(0, 5);
}

const golden: [query: string, ...pages: string[]][] = [
  ["install", "start/install"],
  ["api key", "start/api-keys"],
  ["magic link", "start/passwordless-sign-in"],
  ["row rules", "database/permissions"],
  ["upload a file", "storage/buckets-files"],
  ["presence", "realtime/presence-broadcast"],
  ["cron", "functions/triggers"],
  ["custom domain", "sites/custom-domains"],
  ["webhook signature", "webhooks"],
  ["claude code", "start/mcp", "start/local-mcp"],
  ["backup", "operate/backups"],
  ["smtp", "start/email"],
  ["row.create", "api/reference/client/rows"],
  ["idempotency", "api/idempotency"],
];

for (const [query, ...expected] of golden) {
  test(`AC-13: "${query}" finds ${expected.join(" or ")}`, async ({ page }) => {
    await page.goto("/docs/");
    const found = await search(page, query);
    expect(
      found.some((href) => expected.some((slug) => href === `/docs/${slug}/`)),
      `found ${found.join(", ")}`,
    ).toBe(true);
  });
}

for (const theme of themes) {
  test(`AC-23: the open search box passes axe (${theme})`, async ({ page }) => {
    await open(page, "/docs/", theme);
    await search(page, "backup");
    const results = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
      .analyze();
    expect(results.violations).toEqual([]);
  });
}
