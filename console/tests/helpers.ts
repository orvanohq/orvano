import type { Page } from "@playwright/test";

import { instanceNav, serviceNavItems } from "../src/shell/nav";

export { instanceNav, serviceNavItems };

export const projectId = "prj_01jf8k2m4q0000000000000000";

/** A page path relative to the base URL (`/console/`), so `page.goto(path("/members/"))` works. */
export const path = (route: string) => `.${route}`;

export const projectPath = (route: string, id = projectId) =>
  `${path(route)}?project=${id}`;

/**
 * Waits until React has rendered the page, so client behaviour (links, menus) is live: the theme is set and React
 * has replaced `index.html`'s "Loading the console…" line (spec 0074).
 */
export async function hydrated(page: Page) {
  await page.waitForFunction(
    () =>
      document.documentElement.hasAttribute("data-theme") &&
      document.querySelector("#root > p[role=status]") === null,
  );
  await page.waitForLoadState("networkidle");
}
