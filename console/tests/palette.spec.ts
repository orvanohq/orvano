import { expect, sampleSchema, test } from "./fixtures";
import { hydrated, path, projectPath } from "./helpers";
import {
  openPalette,
  otherKey,
  palette,
  paletteInput,
  paletteKey,
} from "./palette";

test.describe("opening and closing (spec 0088, AC-1 to AC-3)", () => {
  test("the shortcut opens and closes it, and focus returns", async ({
    page,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    const key = await paletteKey(page);
    await page.keyboard.press(key);
    await expect(palette(page)).toBeVisible();
    await expect(paletteInput(page)).toBeFocused();
    await expect(paletteInput(page)).toHaveAttribute(
      "aria-label",
      "Search or run a command",
    );
    await page.keyboard.press(key);
    await expect(palette(page)).toBeHidden();
  });

  test("the other platform's modifier does nothing", async ({ page }) => {
    await page.goto(path("/"));
    await hydrated(page);
    await page.keyboard.press(await otherKey(page));
    await expect(palette(page)).toBeHidden();
  });

  test("the trigger opens it and focus returns to the trigger on Escape", async ({
    page,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    const trigger = page.getByRole("button", {
      name: "Search or run a command",
    });
    await expect(trigger).toHaveAttribute("aria-haspopup", "dialog");
    await trigger.click();
    await expect(palette(page)).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(palette(page)).toBeHidden();
    await expect(trigger).toBeFocused();
  });

  test("a Go to item moves to its page", async ({ page }) => {
    await openPalette(page, projectPath("/project/overview/"));
    await paletteInput(page).fill("logs");
    await page.keyboard.press("Enter");
    await expect(palette(page)).toBeHidden();
    await expect(page).toHaveURL(/\/console\/project\/logs\/\?project=/);
    await expect(page.locator("#route-announcer")).toHaveText("Logs");
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  });
});

test.describe("page actions through an intent (spec 0088, AC-13, AC-14)", () => {
  test("New table opens the Database frame's dialog from another area", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/schema", { status: 200, body: sampleSchema });
    await openPalette(page, projectPath("/project/overview/"));
    await paletteInput(page).fill("new table");
    await palette(page).getByRole("option", { name: "New table" }).click();
    await expect(page).toHaveURL(/\/console\/project\/database\/\?project=/);
    const dialog = page.getByRole("dialog", { name: "New table" });
    await expect(dialog).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(dialog).toBeHidden();
  });

  test("Add column asks for a table, then opens its Schema tab and dialog; closing returns focus to Add column", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/schema", { status: 200, body: sampleSchema });
    await openPalette(page, projectPath("/project/overview/"));
    await paletteInput(page).fill("add col");
    await page.keyboard.press("Enter");
    const input = paletteInput(page);
    await expect(input).toHaveAttribute(
      "aria-label",
      "Add column. Choose a table",
    );
    await expect(input).toHaveValue("");
    // Backspace on the empty input goes back with the earlier query.
    await page.keyboard.press("Backspace");
    await expect(input).toHaveValue("add col");
    await page.keyboard.press("Enter");
    await palette(page)
      .getByRole("option", { name: /^posts/ })
      .click();
    await expect(page).toHaveURL(
      /\/console\/project\/database\/schema\/\?project=.*&table=posts$/,
    );
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await expect(dialog).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(
      page.getByRole("button", { name: "Add column", exact: true }),
    ).toBeFocused();
  });
});
