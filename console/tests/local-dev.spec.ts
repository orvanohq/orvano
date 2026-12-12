import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import { expect, test } from "./fixtures";
import { hydrated, path } from "./helpers";

// Spec 0059, AC-10: a local dev instance (`orvano dev`) says `local_dev` on GET /v1/setup, and the console shows a
// "Local dev" badge with a link to the inbox in the top bar and on the sign in and setup screens.

async function noViolations(page: Page) {
  const results = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
    .analyze();
  expect(
    results.violations.map((v) => ({
      id: v.id,
      nodes: v.nodes.map((n) => n.target),
    })),
  ).toEqual([]);
}

const badge = (page: Page) => page.getByText("Local dev", { exact: true });
const inbox = (page: Page) =>
  page.getByRole("link", { name: "Inbox (local mail)" });

test.describe("the local dev badge", () => {
  test("is not shown on an instance that does not say local_dev", async ({
    page,
    api,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { level: 1, name: "Projects" }),
    ).toBeVisible();
    await expect(badge(page)).toHaveCount(0);
    await expect(inbox(page)).toHaveCount(0);
    expect(api.sent("GET /v1/setup").length).toBeGreaterThan(0);
  });

  test("is not shown when the setup read fails", async ({ page, api }) => {
    api.set("GET /v1/setup", { status: 500, body: {} });
    await page.goto(path("/"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { level: 1, name: "Projects" }),
    ).toBeVisible();
    await expect(badge(page)).toHaveCount(0);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`shows in the top bar with a link to the inbox, and passes axe in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.localDev();
      await page.emulateMedia({ colorScheme });
      await page.goto(path("/"));
      await hydrated(page);
      const header = page.getByRole("banner");
      await expect(
        header.getByText("Local dev", { exact: true }),
      ).toBeVisible();
      await expect(
        header.getByRole("link", { name: "Inbox (local mail)" }),
      ).toHaveAttribute("href", "/mail/");
      await noViolations(page);
    });
  }

  test("shows on the sign in screen", async ({ page, api }) => {
    api.signedOut();
    api.localDev();
    await page.goto(path("/sign-in/"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { level: 1, name: "Sign in" }),
    ).toBeVisible();
    await expect(badge(page)).toBeVisible();
    await expect(inbox(page)).toHaveAttribute("href", "/mail/");
    await noViolations(page);
  });

  test("shows on the setup screen", async ({ page, api }) => {
    api.signedOut(false);
    api.localDev(false);
    await page.goto(path("/setup/"));
    await hydrated(page);
    await expect(page).toHaveURL(/\/console\/setup\/$/);
    await expect(badge(page)).toBeVisible();
    await expect(inbox(page)).toBeVisible();
    await noViolations(page);
  });

  test("the inbox link is reachable with the keyboard", async ({
    page,
    api,
  }) => {
    api.signedOut();
    api.localDev();
    await page.goto(path("/sign-in/"));
    await hydrated(page);
    await expect(badge(page)).toBeVisible();
    for (let i = 0; i < 10; i++) {
      await page.keyboard.press("Tab");
      if (await inbox(page).evaluate((el) => el === document.activeElement)) {
        break;
      }
    }
    await expect(inbox(page)).toBeFocused();
  });
});
