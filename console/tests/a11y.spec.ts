import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import {
  expect,
  page as listPage,
  sampleMigration,
  sampleSchema,
  test,
} from "./fixtures";
import { answerPlan, migrationsPath, review, tablePath } from "./database";
import { hydrated, path, projectPath } from "./helpers";
import {
  answerRecipes,
  authorId,
  listKey,
  recipe,
  rid,
  rowKey,
  rowsPage,
  rowsPath,
} from "./rows";

const pages = [
  ["projects", path("/")],
  ["a project page with the expanded sidebar", projectPath("/project/logs/")],
  ["auth users", projectPath("/project/auth/")],
  [
    "one user",
    `${projectPath("/project/auth/user/")}&user=usr_01jf8k2m4q0000000000000001`,
  ],
  ["sign in methods", projectPath("/project/auth/sign-in-methods/")],
  ["the kit", path("/kit/")],
] as const;

for (const colorScheme of ["light", "dark"] as const) {
  for (const [name, url] of pages) {
    test(`axe finds no WCAG A or AA violations on ${name} in ${colorScheme}`, async ({
      page,
    }) => {
      await page.emulateMedia({ colorScheme });
      await page.goto(url);
      await hydrated(page);
      await expect(page.locator("html")).toHaveAttribute(
        "data-theme",
        colorScheme,
      );
      const results = await new AxeBuilder({ page })
        .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
        .analyze();
      expect(
        results.violations.map((v) => ({
          id: v.id,
          nodes: v.nodes.map((n) => n.target),
        })),
      ).toEqual([]);
    });
  }
}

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

/** A destructive plan: a dropped column with a name to type (spec 0034, AC-17). */
const dropPlan = sampleMigration({
  description: "Drop column posts.slug",
  operations: [{ type: "drop_column", table: "posts", column: "slug" }],
  sql: ['ALTER TABLE "prj_x"."posts" DROP COLUMN "slug"'],
  warnings: [
    {
      operation: 0,
      kind: "destructive",
      target: "posts.slug",
      message: "Every value in posts.slug is deleted.",
    },
  ],
  confirm: ["posts.slug"],
  destructive: true,
});

const databasePages = [
  // Spec 0094, AC-26: where the Database area opens.
  ["the databases page", projectPath("/project/databases/")],
  ["the database landing", projectPath("/project/database/")],
  ["the schema tab", tablePath("schema", "posts")],
  ["the permissions tab", tablePath("permissions", "posts")],
  ["the indexes tab", tablePath("indexes", "posts")],
  ["the migrations page", migrationsPath()],
  ["the SQL console", projectPath("/project/database/sql/")],
] as const;

for (const colorScheme of ["light", "dark"] as const) {
  for (const [name, url] of databasePages) {
    test(`axe finds no WCAG A or AA violations on ${name} in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
      api.set("GET /v1/db/default/migrations", {
        status: 200,
        body: listPage([dropPlan]),
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(url);
      await hydrated(page);
      await expect(page.locator("html")).toHaveAttribute(
        "data-theme",
        colorScheme,
      );
      await noViolations(page);
    });
  }

  test(`axe finds no WCAG A or AA violations on the review of a destructive plan in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
    answerPlan(api, dropPlan);
    await page.emulateMedia({ colorScheme });
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Actions for column slug" }).click();
    await page.getByRole("menuitem", { name: "Drop" }).click();
    await expect(review(page)).toBeVisible();
    await noViolations(page);
  });

  test(`axe finds no WCAG A or AA violations on the migration sheet in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
    api.set("GET /v1/db/default/migrations", {
      status: 200,
      body: listPage([dropPlan]),
    });
    await page.emulateMedia({ colorScheme });
    await page.goto(migrationsPath(`&migration=${dropPlan.id}`));
    await hydrated(page);
    await expect(page.getByRole("dialog", { name: "Migration" })).toBeVisible();
    await noViolations(page);
  });
}

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds no WCAG A or AA violations with the kit side sheet open in ${colorScheme}`, async ({
    page,
  }) => {
    await page.emulateMedia({ colorScheme });
    await page.goto(path("/kit/"));
    await hydrated(page);
    await page.getByRole("button", { name: "dlv_01JF8K2M4Q02" }).click();
    await expect(page.getByRole("dialog")).toHaveCSS("width", "480px");
    const results = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
      .analyze();
    expect(
      results.violations.map((v) => ({
        id: v.id,
        nodes: v.nodes.map((n) => n.target),
      })),
    ).toEqual([]);
  });
}

test("the skip link is the first tab stop and moves focus to main", async ({
  page,
}) => {
  await page.goto(path("/members/"));
  await hydrated(page);
  await page.keyboard.press("Tab");
  const skip = page.getByRole("link", { name: "Skip to main content" });
  await expect(skip).toBeFocused();
  await expect(skip).toBeVisible();
  await page.keyboard.press("Enter");
  await expect(page.locator("main#main")).toBeFocused();
});

test("with reduced motion, sheets, tooltips and hovers have no transition", async ({
  page,
}) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto(path("/kit/"));
  await hydrated(page);
  const button = page.getByRole("button", { name: "Theme" });
  expect(
    await button.evaluate((node) => getComputedStyle(node).transitionDuration),
  ).toBe("0s");
  await page.getByRole("button", { name: "dlv_01JF8K2M4Q01" }).click();
  const sheet = page.getByRole("dialog");
  await expect(sheet).toBeVisible();
  expect(
    await sheet.evaluate((node) => getComputedStyle(node).animationDuration),
  ).toBe("0s");
});

/** The Rows tab's states and open parts (spec 0037, AC-19), each in light and dark. */
const rowsStates: [string, (page: Page) => Promise<void>][] = [
  ["the rows tab with rows of every type", async () => {}],
  [
    "the filter popover",
    async (page) => {
      await page.getByRole("button", { name: "Filter", exact: true }).click();
      await expect(
        page.getByRole("button", { name: "Add filter" }),
      ).toBeVisible();
    },
  ],
  [
    "the sort popover",
    async (page) => {
      await page.getByRole("button", { name: "Sort: none" }).click();
      await expect(
        page.getByRole("button", { name: "Clear sort" }),
      ).toBeVisible();
    },
  ],
  [
    "the row sheet with a field error",
    async (page) => {
      await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
      const title = page.getByRole("dialog").getByLabel(/^title/);
      await title.fill("");
      await page
        .getByRole("dialog")
        .getByRole("button", { name: "Save" })
        .click();
      await expect(page.locator("#row-field-title-error")).toHaveText(
        "Required",
      );
    },
  ],
  [
    "the insert sheet",
    async (page) => {
      await page.getByRole("button", { name: "Insert row" }).click();
      await expect(
        page.getByRole("dialog").getByRole("heading", { name: "Insert row" }),
      ).toBeVisible();
    },
  ],
  [
    "the relation picker",
    async (page) => {
      await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
      await page
        .getByRole("dialog")
        .getByLabel(/^author_id/)
        .click();
      await expect(page.getByRole("option", { name: /Grace/ })).toBeVisible();
    },
  ],
  [
    "the delete confirm dialog",
    async (page) => {
      await page
        .getByRole("checkbox", { name: "Select all rows on this page" })
        .check();
      await page.getByRole("button", { name: "Delete", exact: true }).click();
      await expect(
        page.getByRole("dialog", { name: "Delete 2 rows?" }),
      ).toBeVisible();
    },
  ],
];

for (const colorScheme of ["light", "dark"] as const) {
  for (const [name, open] of rowsStates) {
    test(`axe finds no WCAG A or AA violations on ${name} in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      answerRecipes(api, [recipe(1), recipe(2, { vegan: false, title: "" })]);
      api.set(rowKey("recipes", rid(1)), { status: 200, body: recipe(1) });
      api.set(
        listKey("authors"),
        rowsPage([
          { id: authorId(1), name: "Ada" },
          { id: authorId(2), name: "Grace" },
        ]),
      );
      await page.emulateMedia({ colorScheme });
      await page.goto(rowsPath("recipes"));
      await hydrated(page);
      await expect(page.locator("html")).toHaveAttribute(
        "data-theme",
        colorScheme,
      );
      await open(page);
      await noViolations(page);
    });
  }

  test(`axe finds no WCAG A or AA violations on an empty rows tab in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    answerRecipes(api, []);
    await page.emulateMedia({ colorScheme });
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "No rows yet" }),
    ).toBeVisible();
    await noViolations(page);
  });
}

// The command palette (spec 0088, AC-18, AC-19): open, in the target step and with no results, in both themes, at
// 1440px and at 375px (the icon trigger).
for (const colorScheme of ["light", "dark"] as const) {
  for (const width of [1440, 375]) {
    test(`axe finds no violations in the command palette in ${colorScheme} at ${width}px`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme });
      await page.goto(projectPath("/project/overview/"));
      await hydrated(page);
      await page
        .getByRole("button", { name: "Search or run a command" })
        .click();
      const palette = page.getByRole("dialog", { name: "Command palette" });
      await expect(palette).toBeVisible();
      await noViolations(page);

      const input = palette.getByRole("combobox");
      await input.fill("add col");
      await page.keyboard.press("Enter");
      await expect(input).toHaveAttribute(
        "aria-label",
        "Add column. Choose a table",
      );
      await expect(palette.getByRole("option").first()).toBeVisible();
      await noViolations(page);

      await page.keyboard.press("Escape");
      await input.fill("zzzz qqqq");
      await expect(palette).toContainText("No results for “zzzz qqqq”.");
      await noViolations(page);
    });
  }
}
