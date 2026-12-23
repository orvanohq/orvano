import { expect, test } from "./fixtures";

import { hydrated, projectId, projectPath, tabKey } from "./helpers";

test.use({ viewport: { width: 375, height: 812 } });

test("below 768px the sidebar is a drawer that keeps and returns focus", async ({
  page,
}) => {
  await page.goto(projectPath("/project/auth/"));
  await hydrated(page);
  await expect(page.getByRole("navigation", { name: "Project" })).toBeHidden();

  const toggle = page.getByRole("button", { name: "Sidebar" });
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await expect(toggle).not.toHaveAttribute("aria-controls");
  await toggle.click();

  const drawer = page.getByRole("dialog", { name: "Navigation" });
  await expect(drawer).toBeVisible();
  // The modal hides everything else from assistive tech, the toggle included.
  const hiddenToggle = page.getByRole("button", {
    name: "Sidebar",
    includeHidden: true,
  });
  await expect(hiddenToggle).toHaveAttribute("aria-expanded", "true");
  await expect(hiddenToggle).toHaveAttribute(
    "aria-controls",
    "console-nav-sheet",
  );
  await expect(drawer.getByRole("link", { name: "Database" })).toBeVisible();

  // Focus stays inside while tabbing past every item.
  for (let i = 0; i < 20; i++) {
    await page.keyboard.press(tabKey());
    expect(
      await drawer.evaluate((node) => node.contains(document.activeElement)),
    ).toBe(true);
  }

  await page.keyboard.press("Escape");
  await expect(drawer).toBeHidden();
  await expect(toggle).toBeFocused();
  // Nothing below 1280px is remembered (spec 0074, AC-16).
  expect(
    await page.evaluate(() => localStorage.getItem("orvano:sidebar")),
  ).toBeNull();
});

test("choosing an item closes the drawer, keeps the project and focuses the new page", async ({
  page,
}) => {
  await page.goto(projectPath("/project/auth/"));
  await hydrated(page);
  await page.getByRole("button", { name: "Sidebar" }).click();
  await page
    .getByRole("dialog", { name: "Navigation" })
    .getByRole("link", { name: "Webhooks" })
    .click();
  await expect(page.getByRole("dialog")).toBeHidden();
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Webhooks");
  await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  await expect(page).toHaveURL(
    new RegExp(`/console/project/webhooks/\\?project=${projectId}$`),
  );
});
