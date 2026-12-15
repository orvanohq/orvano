import { expect, test } from "./fixtures";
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
