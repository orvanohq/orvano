import { expect, test } from "./fixtures";

import {
  hydrated,
  instanceNav,
  path,
  projectId,
  projectPath,
  serviceNavItems,
} from "./helpers";

test.describe("instance sidebar", () => {
  test("lists the four instance pages, expanded with their labels, and marks the current one", async ({
    page,
  }) => {
    await page.goto(path("/members/"));
    const nav = page.getByRole("navigation", { name: "Instance" });
    const links = nav.getByRole("link");
    await expect(links).toHaveCount(4);
    for (const [index, item] of instanceNav.entries()) {
      await expect(links.nth(index)).toHaveAccessibleName(item.label);
      // Expanded, the visible text is the name: no aria-label (spec 0074, AC-18).
      await expect(links.nth(index)).not.toHaveAttribute("aria-label");
    }
    await expect(nav.getByRole("link", { name: "Members" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    await expect(
      nav.getByRole("link", { name: "Projects" }),
    ).not.toHaveAttribute("aria-current");
    // 1280px wide: a plain page docks the sidebar expanded at 240px (AC-14).
    expect(
      (await page.locator('[data-slot="sidebar"]').boundingBox())?.width,
    ).toBe(240);
  });

  test("Projects is current only on the projects page", async ({ page }) => {
    await page.goto(path("/"));
    await expect(
      page
        .getByRole("navigation", { name: "Instance" })
        .getByRole("link", { name: "Projects" }),
    ).toHaveAttribute("aria-current", "page");
  });

  test("as the rail, each item has a tooltip with its label on focus", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    const link = page
      .getByRole("navigation", { name: "Project" })
      .getByRole("link", { name: "Logs" });
    await expect(link).toHaveAttribute("aria-label", "Logs");
    await link.focus();
    await expect(page.getByRole("tooltip")).toHaveText("Logs");
  });
});

test.describe("project sidebar", () => {
  test("lists the built services in order with Settings last, carrying the project, and no Projects item", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    const nav = page.getByRole("navigation", { name: "Project" });
    const links = nav.getByRole("link");
    // A release build leaves the placeholders (Sites) out (spec 0074, AC-19).
    const listed = serviceNavItems.filter((item) => !item.stub);
    await expect(links).toHaveCount(listed.length);
    for (const [index, item] of listed.entries()) {
      const link = links.nth(index);
      await expect(link).toHaveAccessibleName(item.label);
      await expect(link).toHaveAttribute(
        "href",
        `/console${item.route}?project=${projectId}`,
      );
    }
    await expect(links.last()).toHaveAccessibleName("Settings");
    await expect(nav.getByRole("link", { name: "Projects" })).toHaveCount(0);
    await expect(nav.getByRole("link", { name: "Logs" })).toHaveAttribute(
      "aria-current",
      "page",
    );
  });

  test("the top bar shows the mark, the instance address and the project switcher", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/storage/"));
    const header = page.getByRole("banner").first();
    await expect(header.getByRole("link", { name: "Orvano" })).toBeVisible();
    // The address apps call, from the server's settings, never the host this page is on (spec 0105, AC-13).
    await expect(header.getByText("orvano.example.com")).toBeVisible();
    await expect(
      header.getByRole("button", { name: "recipes-prod, switch project" }),
    ).toHaveAttribute("title", projectId);
    expect((await header.boundingBox())?.height).toBe(48);
  });
});

test.describe("project guard", () => {
  for (const [name, query] of [
    ["missing", ""],
    ["invalid", "?project=bad%20id"],
    ["unknown", "?project=prj_01jf8k2m4q00000000000000zz"],
  ] as const) {
    test(`a ${name} project id replaces the address with /console/`, async ({
      page,
    }) => {
      await page.goto(path("/members/"));
      await hydrated(page);
      await page.goto(`${path("/project/database/")}${query}`);
      await expect(page).toHaveURL(/\/console\/$/);
      await expect(page.getByRole("heading", { level: 1 })).toHaveText(
        "Projects",
      );
      // The project page left no history entry: going back lands on Members.
      await page.goBack();
      await expect(page).toHaveURL(/\/console\/members\/$/);
    });
  }

  test("never shows project content for an invalid id", async ({ page }) => {
    await page.goto(`${path("/project/database/")}?project=nope`);
    await expect(page).toHaveURL(/\/console\/$/);
    await expect(page.getByRole("heading", { name: "Database" })).toHaveCount(
      0,
    );
  });
});

test.describe("placeholder pages and titles", () => {
  // Every instance page and every built project page has its own spec file. The placeholders (Sites today) are
  // shown by the dev server only; a release build sends their addresses to the project's Database page (spec 0074, AC-19).
  for (const item of serviceNavItems.filter((i) => i.stub)) {
    test(`${item.title} goes to the project's Database page without a history entry`, async ({
      page,
    }) => {
      await page.goto(path("/members/"));
      await hydrated(page);
      await page.goto(projectPath(item.route));
      await expect(page).toHaveURL(
        new RegExp(`/console/project/database/\\?project=${projectId}$`),
      );
      await expect(page).toHaveTitle("Database · Orvano");
      await page.goBack();
      await expect(page).toHaveURL(/\/console\/members\/$/);
    });
  }

  test("a placeholder with a bad project still goes to Projects", async ({
    page,
  }) => {
    await page.goto(`${path("/project/sites/")}?project=nope`);
    await expect(page).toHaveURL(/\/console\/$/);
  });

  test("the kit page has its title, no navigation and no sidebar toggle", async ({
    page,
  }) => {
    await page.goto(path("/kit/"));
    await expect(page).toHaveTitle("Base components · Orvano");
    await expect(page.getByRole("navigation")).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Sidebar" })).toHaveCount(0);
  });
});

test.describe("not found", () => {
  test("an unknown page answers 404 with a link back to Projects and no rail", async ({
    page,
  }) => {
    const response = await page.goto(path("/no-such-page/"));
    expect(response?.status()).toBe(404);
    await expect(page).toHaveTitle("Page not found · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Page not found",
    );
    await expect(page.getByRole("navigation")).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Sidebar" })).toHaveCount(0);
    await hydrated(page);
    await page
      .getByRole("main")
      .getByRole("link", { name: "your projects" })
      .click();
    await expect(page).toHaveURL(/\/console\/$/);
  });

  test("an unknown project page has no rail either", async ({ page }) => {
    await page.goto(`${path("/project/nope/")}?project=${projectId}`);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Page not found",
    );
    await hydrated(page);
    await expect(page.getByRole("navigation")).toHaveCount(0);
  });
});
