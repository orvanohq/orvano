import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import {
  databaseInfo,
  expect,
  page as listPage,
  problem,
  sampleSchema,
  signedIn,
  test,
  type ApiMock,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";
import { item, openPalette, paletteInput } from "./palette";

/** Spec 0094, AC-26: the Databases page, Create and Delete, the switcher, `?database=` and its not found state. */

const databasesPath = projectPath("/project/databases/");
const analyticsPath = `${projectPath("/project/database/")}&database=analytics`;

const analytics = databaseInfo("analytics", { table_count: 2 });
const listKey = "GET /v1/db/databases";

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

/** The project holds `default` and `analytics`; `analytics` has the sample tables. */
function twoDatabases(api: ApiMock) {
  api.set(listKey, {
    status: 200,
    body: listPage([databaseInfo("default", { table_count: 1 }), analytics]),
  });
  api.set("GET /v1/db/analytics/schema", { status: 200, body: sampleSchema });
  api.set("GET /v1/db/analytics/schema/stats", {
    status: 200,
    body: { tables: [] },
  });
  api.set("GET /v1/db/analytics/migrations", {
    status: 200,
    body: listPage([]),
  });
}

const asRole = (role: "viewer" | "developer" | "admin") => ({
  status: 200,
  body: { ...signedIn, role },
});

const databasesTable = (page: Page) =>
  page.getByRole("region", { name: "Databases" }).getByRole("table");

test("the rail's Database opens the Databases page, which lists default and the others", async ({
  page,
  api,
}) => {
  twoDatabases(api);
  await page.goto(projectPath("/project/overview/"));
  await hydrated(page);
  await page.getByRole("link", { name: "Database" }).first().click();

  await expect(page).toHaveURL(/\/console\/project\/databases\/\?project=/);
  await expect(page).toHaveTitle("Databases · Orvano");
  await expect(
    page.getByRole("heading", { level: 1, name: "Databases" }),
  ).toBeVisible();
  const rows = databasesTable(page).getByRole("row");
  await expect(rows).toHaveCount(3);
  await expect(rows.nth(1)).toContainText("default");
  await expect(rows.nth(1)).toContainText("Default");
  await expect(rows.nth(1)).toContainText("Postgres");
  await expect(rows.nth(2)).toContainText("analytics");
  await expect(rows.nth(2)).toContainText("Postgres");
  await expect(rows.nth(2)).toContainText("2");
  // default is never deletable (AC-1); the others are, for developers and up.
  await expect(
    page.getByRole("button", { name: "Delete database default" }),
  ).toHaveCount(0);
  await expect(
    page.getByRole("button", { name: "Delete database analytics" }),
  ).toBeVisible();
  // Backups are project wide, so they are linked here.
  await expect(page.getByRole("link", { name: "Backups" })).toHaveAttribute(
    "href",
    /\/console\/project\/databases\/backups\/\?project=/,
  );
});

test("choosing a database opens its tables with ?database= in the address", async ({
  page,
  api,
}) => {
  twoDatabases(api);
  await page.goto(databasesPath);
  await hydrated(page);
  await databasesTable(page).getByRole("link", { name: "analytics" }).click();

  await expect(page).toHaveURL(
    /\/console\/project\/database\/\?project=prj_\w+&database=analytics$/,
  );
  const tables = page.getByRole("navigation", { name: "Tables" });
  const posts = tables.getByRole("link", { name: /^posts/ });
  await expect(posts).toHaveAttribute("href", /database=analytics&table=posts/);
  await expect(
    tables.getByRole("link", { name: "Migrations" }),
  ).toHaveAttribute("href", /database=analytics/);
  // `default` keeps its old addresses: no `?database=`.
  await page.goto(projectPath("/project/database/"));
  await hydrated(page);
  await expect(
    page
      .getByRole("navigation", { name: "Tables" })
      .getByRole("link", { name: "Migrations" }),
  ).not.toHaveAttribute("href", /database=/);
});

test("Create database names it, shows Postgres as the type, and opens the new database", async ({
  page,
  api,
}) => {
  api.set("POST /v1/db/databases", {
    status: 201,
    body: analytics,
  });
  await page.goto(databasesPath);
  await hydrated(page);
  await page.getByRole("button", { name: "Create database" }).click();
  const dialog = page.getByRole("dialog", { name: "Create database" });
  await expect(dialog.getByRole("combobox", { name: "Type" })).toHaveText(
    "Postgres",
  );

  // The name rule and the reserved names are checked before the call.
  await dialog.getByRole("textbox", { name: "Name" }).fill("Analytics");
  await dialog.getByRole("button", { name: "Create database" }).click();
  await expect(dialog.getByText(/Start with a lowercase letter/)).toBeVisible();
  await dialog.getByRole("textbox", { name: "Name" }).fill("backups");
  await dialog.getByRole("button", { name: "Create database" }).click();
  await expect(dialog.getByText(/keeps this name for itself/)).toBeVisible();
  expect(api.sent("POST /v1/db/databases")).toHaveLength(0);

  twoDatabases(api);
  await dialog.getByRole("textbox", { name: "Name" }).fill("analytics");
  await dialog.getByRole("button", { name: "Create database" }).click();

  await expect(page).toHaveURL(/database=analytics$/);
  const sent = api.sent("POST /v1/db/databases");
  expect(sent).toHaveLength(1);
  expect(sent[0].body).toEqual({ name: "analytics", type: "postgres" });
});

test("a name the project already has stays in the dialog with the field's error", async ({
  page,
  api,
}) => {
  api.set(
    "POST /v1/db/databases",
    problem(409, "db.database_exists", "A database named analytics exists."),
  );
  await page.goto(databasesPath);
  await hydrated(page);
  await page.getByRole("button", { name: "Create database" }).click();
  const dialog = page.getByRole("dialog", { name: "Create database" });
  await dialog.getByRole("textbox", { name: "Name" }).fill("analytics");
  await dialog.getByRole("button", { name: "Create database" }).click();
  await expect(
    dialog.getByText("This project already has a database with this name."),
  ).toBeVisible();
  await expect(dialog.getByRole("textbox", { name: "Name" })).toBeFocused();
});

test("Delete says what goes with the database, needs its name typed, and reads the list again", async ({
  page,
  api,
}) => {
  twoDatabases(api);
  api.set("DELETE /v1/db/databases/analytics", { status: 204 });
  await page.goto(databasesPath);
  await hydrated(page);
  await page.getByRole("button", { name: "Delete database analytics" }).click();

  const dialog = page.getByRole("dialog", { name: "Delete analytics?" });
  await expect(dialog).toContainText(
    "Its 2 tables and every row in them are deleted.",
  );
  await expect(dialog).toContainText(
    "its migration history and its SQL console login",
  );
  await expect(dialog).toContainText("Files in storage stay");
  const confirm = dialog.getByRole("button", { name: "Delete database" });
  await expect(confirm).toBeDisabled();
  await dialog
    .getByRole("textbox", { name: /Type analytics to confirm/ })
    .fill("analytic");
  await expect(confirm).toBeDisabled();

  api.set(listKey, {
    status: 200,
    body: listPage([databaseInfo("default", { table_count: 1 })]),
  });
  await dialog
    .getByRole("textbox", { name: /Type analytics to confirm/ })
    .fill("analytics");
  await confirm.click();

  await expect(dialog).toBeHidden();
  const sent = api.sent("DELETE /v1/db/databases/analytics");
  expect(sent).toHaveLength(1);
  expect(sent[0].search).toBe("?confirm=analytics");
  await expect(databasesTable(page).getByRole("row")).toHaveCount(2);
  await expect(
    page.getByRole("status").filter({ hasText: "Database analytics deleted." }),
  ).toBeAttached();
  await expect(
    page.getByRole("heading", { level: 1, name: "Databases" }),
  ).toBeFocused();
});

test("Close and Escape give focus back to the row's Delete button", async ({
  page,
  api,
}) => {
  twoDatabases(api);
  await page.goto(databasesPath);
  await hydrated(page);
  const opener = page.getByRole("button", {
    name: "Delete database analytics",
  });
  await opener.click();
  const dialog = page.getByRole("dialog", { name: "Delete analytics?" });
  await dialog.getByRole("button", { name: "Close" }).click();
  await expect(dialog).toBeHidden();
  await expect(opener).toBeFocused();

  await opener.click();
  await expect(dialog).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
  await expect(opener).toBeFocused();
  expect(api.sent("DELETE /v1/db/databases/analytics")).toHaveLength(0);
});

test("a busy database answers in the delete dialog and stays", async ({
  page,
  api,
}) => {
  twoDatabases(api);
  api.set(
    "DELETE /v1/db/databases/analytics",
    problem(409, "db.database_busy", "The database is busy.", {
      hint: "Try again in a moment.",
    }),
  );
  await page.goto(databasesPath);
  await hydrated(page);
  await page.getByRole("button", { name: "Delete database analytics" }).click();
  const dialog = page.getByRole("dialog", { name: "Delete analytics?" });
  await dialog
    .getByRole("textbox", { name: /Type analytics to confirm/ })
    .fill("analytics");
  await dialog.getByRole("button", { name: "Delete database" }).click();
  await expect(dialog.getByRole("alert")).toContainText(
    "The database is busy.",
  );
  await expect(dialog).toBeVisible();
});

test("a viewer sees the list only", async ({ page, api }) => {
  twoDatabases(api);
  api.set("GET /v1/account/session", asRole("viewer"));
  await page.goto(databasesPath);
  await hydrated(page);
  await expect(databasesTable(page).getByRole("row")).toHaveCount(3);
  await expect(
    page.getByRole("button", { name: "Create database" }),
  ).toHaveCount(0);
  await expect(
    page.getByRole("button", { name: /^Delete database/ }),
  ).toHaveCount(0);
  await expect(page.getByText("You have read access.")).toBeVisible();
});

test("the switcher in the area's header moves ?database= and keeps the Migrations page", async ({
  page,
  api,
}) => {
  twoDatabases(api);
  await page.goto(projectPath("/project/database/migrations/"));
  await hydrated(page);
  const header = page.getByRole("navigation", { name: "Database" });
  await expect(header.getByRole("link", { name: "Databases" })).toBeVisible();
  await header.getByRole("button", { name: /Database\s*default/ }).click();
  await page.getByRole("menuitemradio", { name: "analytics" }).click();

  await expect(page).toHaveURL(
    /\/console\/project\/database\/migrations\/\?project=prj_\w+&database=analytics$/,
  );
  await expect(
    header.getByRole("button", { name: /Database\s*analytics/ }),
  ).toBeVisible();
  await expect
    .poll(() => api.sent("GET /v1/db/analytics/migrations").length)
    .toBeGreaterThan(0);

  // From a table, a switch opens the other database's table list, since the table may not be there.
  await page.goto(`${analyticsPath}&table=posts`);
  await hydrated(page);
  await header.getByRole("button", { name: /Database\s*analytics/ }).click();
  await page.getByRole("menuitemradio", { name: "default" }).click();
  await expect(page).toHaveURL(
    /\/console\/project\/database\/\?project=prj_\w+$/,
  );
});

test("a ?database= the project no longer has shows Database not found with a way back", async ({
  page,
  api,
}) => {
  api.set(
    "GET /v1/db/gone/schema",
    problem(404, "db.database_not_found", "This project has no database gone."),
  );
  await page.goto(
    `${projectPath("/project/database/schema/")}&database=gone&table=posts`,
  );
  await hydrated(page);
  await expect(
    page.getByRole("heading", { level: 2, name: "Database not found" }),
  ).toBeVisible();
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("gone");
  await expect(
    page.getByRole("navigation", { name: "Table pages" }),
  ).toHaveCount(0);
  await page.getByRole("link", { name: "See all databases" }).click();
  await expect(page).toHaveURL(/\/console\/project\/databases\/\?project=/);
});

test("reads are kept apart per database: a table of analytics reads its rows there", async ({
  page,
  api,
}) => {
  twoDatabases(api);
  api.set("GET /v1/db/analytics/tables/posts/rows", {
    status: 200,
    body: listPage([]),
  });
  api.set("GET /v1/db/analytics/tables/posts/rows/count", {
    status: 200,
    body: { count: 0 },
  });
  await page.goto(`${analyticsPath}&table=posts`);
  await hydrated(page);
  await expect
    .poll(() => api.sent("GET /v1/db/analytics/tables/posts/rows").length)
    .toBeGreaterThan(0);
  expect(api.sent("GET /v1/db/default/tables/posts/rows")).toHaveLength(0);
  const tabs = page.getByRole("navigation", { name: "Table pages" });
  await expect(tabs.getByRole("link", { name: "Schema" })).toHaveAttribute(
    "href",
    /database=analytics&table=posts/,
  );
});

test("the palette opens a database and lists the open database's tables", async ({
  page,
  api,
}) => {
  twoDatabases(api);
  await openPalette(page, analyticsPath);
  const input = paletteInput(page);
  await input.fill("analytics");
  await expect(item(page, "database:analytics")).toContainText(
    "Open database analytics",
  );
  await input.fill("posts");
  const posts = item(page, "table:posts");
  await expect(posts).toBeVisible();
  await posts.click();
  await expect(page).toHaveURL(/database=analytics&table=posts$/);
});

test("the palette's Create database opens the dialog on the Databases page", async ({
  page,
}) => {
  await openPalette(page, projectPath("/project/overview/"));
  await paletteInput(page).fill("create database");
  await item(page, "database.create").click();
  await expect(page).toHaveURL(/\/console\/project\/databases\/\?project=/);
  await expect(
    page.getByRole("dialog", { name: "Create database" }),
  ).toBeVisible();
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds no WCAG A or AA violations on the Databases page in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    twoDatabases(api);
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(databasesPath);
    await hydrated(page);
    await expect(databasesTable(page).getByRole("row")).toHaveCount(3);
    await axe(page);
  });

  test(`axe finds no WCAG A or AA violations on the Create and Delete dialogs in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    twoDatabases(api);
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(databasesPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Create database" }).click();
    await expect(
      page.getByRole("dialog", { name: "Create database" }),
    ).toBeVisible();
    await axe(page);
    await page.keyboard.press("Escape");
    await page
      .getByRole("button", { name: "Delete database analytics" })
      .click();
    await expect(
      page.getByRole("dialog", { name: "Delete analytics?" }),
    ).toBeVisible();
    await axe(page);
  });

  test(`axe finds no WCAG A or AA violations on Database not found and the open switcher in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    twoDatabases(api);
    api.set(
      "GET /v1/db/gone/schema",
      problem(404, "db.database_not_found", "No database gone."),
    );
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(`${projectPath("/project/database/")}&database=gone`);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Database not found" }),
    ).toBeVisible();
    await axe(page);
    await page.goto(analyticsPath);
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Database" })
      .getByRole("button", { name: /Database\s*analytics/ })
      .click();
    await expect(page.getByRole("menu")).toBeVisible();
    await axe(page);
  });
}
