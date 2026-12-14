import type { Page } from "@playwright/test";

import { expect, test } from "./fixtures";
import { hydrated, projectPath } from "./helpers";

/** The docked sidebar's element and its width: 240 expanded, 56 as the rail (spec 0074, AC-14). */
const sidebar = (page: Page) => page.locator('[data-slot="sidebar"]');
const width = async (page: Page) =>
  Math.round((await sidebar(page).boundingBox())?.width ?? 0);
const stored = (page: Page) =>
  page.evaluate(() => localStorage.getItem("orvano:sidebar"));
const toggle = (page: Page) => page.getByRole("button", { name: "Sidebar" });

test.describe("at 1440px", () => {
  test.use({ viewport: { width: 1440, height: 900 } });

  test("a plain page is expanded and a panel page is the rail, by default", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    expect(await width(page)).toBe(240);
    await expect(toggle(page)).toHaveAttribute("aria-expanded", "true");
    await expect(toggle(page)).toHaveAttribute("aria-controls", "console-nav");

    await page
      .getByRole("navigation", { name: "Project" })
      .getByRole("link", { name: "Database" })
      .click();
    await expect(page).toHaveTitle("Database · Orvano");
    expect(await width(page)).toBe(56);
    await expect(toggle(page)).toHaveAttribute("aria-expanded", "false");
    // A move to the other page kind applies at once, never animated (AC-17).
    await expect(sidebar(page)).not.toHaveAttribute("data-animating");
  });

  test("a toggle is remembered per page kind and survives a reload", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    await toggle(page).click();
    // The toggle animates the width and keeps focus (AC-15, AC-17).
    await expect(sidebar(page)).toHaveAttribute("data-animating", "");
    await expect(toggle(page)).toBeFocused();
    await expect(toggle(page)).toHaveAttribute("aria-expanded", "true");
    await expect.poll(() => width(page)).toBe(240);
    expect(JSON.parse((await stored(page)) ?? "{}")).toEqual({
      panel: "expanded",
    });

    await page.goto(projectPath("/project/storage/"));
    await hydrated(page);
    expect(await width(page)).toBe(240);

    // The plain kind keeps its own default, and a toggle there writes only its field.
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    expect(await width(page)).toBe(240);
    await toggle(page).click();
    await expect.poll(() => width(page)).toBe(56);
    expect(JSON.parse((await stored(page)) ?? "{}")).toEqual({
      panel: "expanded",
      plain: "collapsed",
    });
  });

  test("a stored value that does not parse means the defaults", async ({
    page,
  }) => {
    await page.addInitScript(() =>
      localStorage.setItem("orvano:sidebar", "not json"),
    );
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    expect(await width(page)).toBe(240);
  });

  test("⌘B or Ctrl+B toggles, except in a field", async ({ page }) => {
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    await page.getByRole("heading", { level: 1 }).focus();
    await page.keyboard.press("Control+b");
    await expect.poll(() => width(page)).toBe(56);
    await page.keyboard.press("Meta+b");
    await expect.poll(() => width(page)).toBe(240);

    const field = page.getByRole("searchbox", { name: "Search messages" });
    await field.focus();
    await page.keyboard.press("Control+b");
    await page.waitForTimeout(300);
    expect(await width(page)).toBe(240);
  });

  test("expanded, Approvals shows the pending count, named in words", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/approvals/count", {
      status: 200,
      body: { pending: 2 },
    });
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    await expect(
      page
        .getByRole("navigation", { name: "Project" })
        .getByRole("link", { name: /^Approvals\W+2 pending approvals$/ }),
    ).toBeVisible();
  });
});

test.describe("from 768 to 1279px", () => {
  test.use({ viewport: { width: 1024, height: 768 } });

  test("the sidebar is the rail and the toggle opens the labelled list in a sheet, storing nothing", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    expect(await width(page)).toBe(56);
    await expect(toggle(page)).toHaveAttribute("aria-expanded", "false");
    await expect(toggle(page)).not.toHaveAttribute("aria-controls");

    await toggle(page).click();
    const sheet = page.getByRole("dialog", { name: "Navigation" });
    await expect(sheet).toBeVisible();
    await expect(sheet.getByRole("link", { name: "Webhooks" })).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(sheet).toBeHidden();
    await expect(toggle(page)).toBeFocused();
    expect(await stored(page)).toBeNull();
  });

  test("crossing to 1280px closes the sheet and restores the stored state", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    await toggle(page).click();
    await expect(
      page.getByRole("dialog", { name: "Navigation" }),
    ).toBeVisible();
    await page.setViewportSize({ width: 1400, height: 800 });
    await expect(page.getByRole("dialog", { name: "Navigation" })).toBeHidden();
    await expect.poll(() => width(page)).toBe(240);
    await page.setViewportSize({ width: 1000, height: 800 });
    await expect.poll(() => width(page)).toBe(56);
  });
});
