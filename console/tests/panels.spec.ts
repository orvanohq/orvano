import { expect, sampleSchema, signedIn, test } from "./fixtures";
import { hydrated, projectId, projectPath, tabKey } from "./helpers";
import { settingsNavItems } from "../src/shell/nav";

test.describe("at 1440px", () => {
  test.use({ viewport: { width: 1440, height: 900 } });

  test("the Tables panel is a column outside main, and the skip link lands in main past it", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    const panel = page.getByRole("navigation", { name: "Tables" });
    await expect(panel.getByRole("link", { name: "posts" })).toBeVisible();
    expect(await panel.evaluate((node) => node.closest("main") === null)).toBe(
      true,
    );
    // The column is 224px with its border; the panel fills it.
    expect(
      Math.round((await panel.locator("..").boundingBox())?.width ?? 0),
    ).toBe(224);
    // No picker at this width (spec 0074, AC-21 and AC-22).
    await expect(page.getByRole("button", { name: "Tables" })).toHaveCount(0);

    await page.keyboard.press(tabKey());
    await page
      .getByRole("link", { name: "Skip to main content" })
      .press("Enter");
    expect(
      await page.evaluate(
        () => document.activeElement?.closest("main#main") !== null,
      ),
    ).toBe(true);
  });

  test("each panel names its landmark", async ({ page }) => {
    for (const [route, name] of [
      ["/project/storage/", "Buckets"],
      ["/project/functions/", "Functions"],
      ["/project/settings/", "Settings"],
    ] as const) {
      await page.goto(projectPath(route));
      await hydrated(page);
      await expect(page.getByRole("navigation", { name })).toBeVisible();
    }
  });
});

test.describe("below 1024px", () => {
  test.use({ viewport: { width: 390, height: 844 } });

  test("a picker opens the panel in a sheet, and choosing closes it and returns focus", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    await expect(page.getByRole("navigation", { name: "Tables" })).toHaveCount(
      0,
    );
    const picker = page.getByRole("button", { name: "Tables" });
    await picker.click();
    const sheet = page.getByRole("dialog", { name: "Tables" });
    await sheet.getByRole("link", { name: "posts" }).click();
    await expect(sheet).toBeHidden();
    const chosen = page.getByRole("button", { name: "Table: posts" });
    await expect(chosen).toBeFocused();
  });
});

test.describe("project Settings pages", () => {
  test("each section has its own page, title and panel item", async ({
    page,
  }) => {
    for (const item of settingsNavItems) {
      await page.goto(projectPath(item.route));
      await hydrated(page);
      await expect(page).toHaveTitle(`${item.title} · Orvano`);
      await expect(
        page
          .getByRole("navigation", { name: "Settings" })
          .getByRole("link", { name: item.label }),
      ).toHaveAttribute("aria-current", "page");
    }
  });

  test("a developer sees no Delete project and is sent to General from its address", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    await page.goto(projectPath("/project/settings/api-keys/"));
    await hydrated(page);
    await expect(
      page
        .getByRole("navigation", { name: "Settings" })
        .getByRole("link", { name: "Delete project" }),
    ).toHaveCount(0);
    await page.goto(projectPath("/project/settings/delete/"));
    await expect(page).toHaveURL(
      new RegExp(`/console/project/settings/\\?project=${projectId}$`),
    );
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("General");
  });
});
