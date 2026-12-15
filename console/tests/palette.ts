import type { Page } from "@playwright/test";

import { expect } from "./fixtures";
import { hydrated } from "./helpers";

/** Whether the page runs on macOS, by the console's own rule (`isMac()` in `src/lib/keys.ts`). */
export async function onMac(page: Page): Promise<boolean> {
  return page.evaluate(() => {
    const nav = navigator as Navigator & {
      userAgentData?: { platform?: string };
    };
    return /mac|iphone|ipad/i.test(nav.userAgentData?.platform ?? nav.platform);
  });
}

/** The palette shortcut on this platform: ⌘K on macOS, Ctrl+K elsewhere (spec 0088, AC-1). */
export async function paletteKey(page: Page): Promise<string> {
  return (await onMac(page)) ? "Meta+k" : "Control+k";
}

/** The shortcut that must not open the palette on this platform (Ctrl+K on macOS, ⌘K elsewhere). */
export async function otherKey(page: Page): Promise<string> {
  return (await onMac(page)) ? "Control+k" : "Meta+k";
}

export const palette = (page: Page) =>
  page.getByRole("dialog", { name: "Command palette" });

export const paletteInput = (page: Page) => palette(page).getByRole("combobox");

/** Opens `path`, waits for React, and opens the palette with the keyboard. */
export async function openPalette(page: Page, path?: string) {
  if (path) {
    await page.goto(path);
    await hydrated(page);
  }
  await page.keyboard.press(await paletteKey(page));
  await expect(palette(page)).toBeVisible();
  await expect(paletteInput(page)).toBeFocused();
}

/** Types `text` in the palette and waits for `option` to be the highlighted item, then chooses it with Enter. */
export async function choose(
  page: Page,
  text: string,
  option: string | RegExp,
) {
  await paletteInput(page).fill(text);
  const item = palette(page).getByRole("option", { name: option }).first();
  await item.click();
}
