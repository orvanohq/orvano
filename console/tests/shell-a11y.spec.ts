import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import {
  expect,
  page as listPage,
  sampleProject,
  sampleSchema,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

/** Axe on the shell's new states (spec 0074, AC-14 to AC-23), in both themes. */
async function axe(page: Page) {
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

for (const colorScheme of ["light", "dark"] as const) {
  test.describe(`in ${colorScheme}`, () => {
    test.beforeEach(async ({ page }) => {
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    });

    test("the rail with the Tables column, and the project switcher open", async ({
      page,
      api,
    }) => {
      api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
      api.set("GET /v1/projects", {
        status: 200,
        body: listPage([sampleProject]),
      });
      await page.setViewportSize({ width: 1440, height: 900 });
      await page.goto(projectPath("/project/database/"));
      await hydrated(page);
      await axe(page);
      await page
        .getByRole("button", { name: "recipes-prod, switch project" })
        .click();
      await expect(
        page.getByRole("combobox", { name: "Search projects" }),
      ).toBeFocused();
      await axe(page);
    });

    test("the Settings column on an API keys page", async ({ page }) => {
      await page.goto(projectPath("/project/settings/api-keys/"));
      await hydrated(page);
      await axe(page);
    });

    test("the navigation sheet from the rail", async ({ page }) => {
      await page.setViewportSize({ width: 1024, height: 768 });
      await page.goto(projectPath("/project/logs/"));
      await hydrated(page);
      await axe(page);
      await page.getByRole("button", { name: "Sidebar" }).click();
      await expect(
        page.getByRole("dialog", { name: "Navigation" }),
      ).toBeVisible();
      await axe(page);
    });

    test("the drawer and the panel picker on a phone", async ({
      page,
      api,
    }) => {
      api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
      await page.setViewportSize({ width: 390, height: 844 });
      await page.goto(projectPath("/project/database/"));
      await hydrated(page);
      await axe(page);
      await page.getByRole("button", { name: "Tables" }).click();
      await expect(page.getByRole("dialog", { name: "Tables" })).toBeVisible();
      await axe(page);
      await page.keyboard.press("Escape");
      await page.getByRole("button", { name: "Sidebar" }).click();
      await expect(
        page.getByRole("dialog", { name: "Navigation" }),
      ).toBeVisible();
      await axe(page);
    });
  });
}
