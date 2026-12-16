import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { DbSqlResult, Project } from "@orvano/management";

import {
  expect,
  problem,
  sampleProject,
  sampleSchema,
  signedIn,
  test,
  type Answer,
  type ApiMock,
} from "./fixtures";
import { lastBody } from "./database";
import { hydrated, projectPath } from "./helpers";

/** The SQL console's address (spec 0039, AC-20). */
const sqlPath = (project = sampleProject.id) =>
  projectPath("/project/database/sql/", project);
const sqlKey = "POST /v1/db/default/sql";

const otherProject: Project = {
  ...sampleProject,
  id: "prj_01jf8k2m4q0000000000000009",
  name: "recipes-dev",
};

const longValue = `${"abcdefghij".repeat(25)}END`;

/** A result with a `NULL`, a value over 200 characters and a duplicate column name. */
function sqlResult(extra: Partial<DbSqlResult> = {}): DbSqlResult {
  return {
    columns: [
      { name: "id", type: "integer" },
      { name: "title", type: "text" },
      { name: "?column?", type: "text" },
    ],
    rows: [
      ["1", "Hello", null],
      ["2", "Second", longValue],
    ],
    row_count: 2,
    truncated: false,
    values_truncated: false,
    duration_ms: 34,
    ...extra,
  };
}

const ok = (result: DbSqlResult = sqlResult()): Answer => ({
  status: 200,
  body: result,
});

const editor = (page: Page) => page.getByRole("textbox", { name: "Query" });
const runButton = (page: Page) =>
  page.getByRole("button", { name: "Run query" });
const results = (page: Page) => page.getByRole("region", { name: "Results" });
/** The page's polite live region (the frame has its own status region before it). */
const summary = (page: Page) =>
  page
    .getByRole("region", { name: "Query result" })
    .getByRole("status", { includeHidden: true });
const errorBox = (page: Page) =>
  page
    .getByRole("region", { name: "Query result" })
    .getByRole("alert", { includeHidden: true });

function signInAs(api: ApiMock, role: "viewer" | "developer") {
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role },
  });
}

/** The editor text saved for a project. */
const saved = (page: Page, project: string) =>
  page.evaluate(
    (key) => window.sessionStorage.getItem(key),
    `orvano.sql.${project}`,
  );

async function open(page: Page, project = sampleProject.id) {
  await page.goto(sqlPath(project));
  await hydrated(page);
  await expect(editor(page)).toBeVisible();
}

async function typeAndRun(page: Page, sql = "SELECT * FROM posts") {
  await editor(page).fill(sql);
  await editor(page).press("Control+Enter");
}

/**
 * Holds every `POST /v1/db/default/sql` until `release` is called, so the running state can be seen; a held request the page
 * aborts is left alone.
 */
async function holdSql(page: Page, answer: DbSqlResult = sqlResult()) {
  let release!: () => void;
  const held = new Promise<void>((resolve) => {
    release = resolve;
  });
  await page.route("**/v1/db/default/sql", async (route) => {
    await held;
    await route
      .fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(answer),
      })
      .catch(() => {});
  });
  return release;
}

async function noViolations(page: Page) {
  const found = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
    .analyze();
  expect(
    found.violations.map((v) => ({
      id: v.id,
      nodes: v.nodes.map((n) => n.target),
    })),
  ).toEqual([]);
}

test.beforeEach(({ api }) => {
  api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
  api.set(`GET /v1/projects/${otherProject.id}`, {
    status: 200,
    body: otherProject,
  });
});

test.describe("the SQL console page (spec 0039, AC-20)", () => {
  test("the page, its heading, its controls and the table panel link", async ({
    page,
  }) => {
    await open(page);
    await expect(page).toHaveTitle("SQL console · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "SQL console",
    );
    await expect(page.getByText("cannot change data")).toBeVisible();
    const query = editor(page);
    await expect(query).toHaveAttribute("spellcheck", "false");
    await expect(query).toHaveAttribute("autocorrect", "off");
    await expect(query).toHaveAttribute("autocapitalize", "off");
    await expect(query).toHaveAttribute("maxlength", "100000");
    await expect(query).toHaveAccessibleDescription(/Ctrl\+Enter/);
    await expect(page.getByRole("combobox", { name: "Row limit" })).toHaveText(
      "500",
    );
    await expect(
      page.getByText("Run a query to see its rows here."),
    ).toBeVisible();
    await expect(
      page
        .getByRole("navigation", { name: "Tables" })
        .getByRole("link", { name: "SQL console" }),
    ).toHaveAttribute("aria-current", "page");
  });

  test("a developer reaches it from the table panel", async ({ page, api }) => {
    signInAs(api, "developer");
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Tables" })
      .getByRole("link", { name: "SQL console" })
      .click();
    await expect(page).toHaveURL(/\/project\/database\/sql\/\?project=/);
    await expect(editor(page)).toBeVisible();
  });

  test("Tab moves focus out of the editor", async ({ page }) => {
    await open(page);
    await editor(page).fill("SELECT 1");
    await editor(page).press("Tab");
    await expect(editor(page)).not.toBeFocused();
    await expect(editor(page)).toHaveValue("SELECT 1");
  });

  test("empty text says so and sends nothing", async ({ page, api }) => {
    await open(page);
    await editor(page).fill("   \n  ");
    await runButton(page).click();
    await expect(page.getByText("Write a query first.")).toBeVisible();
    await expect(editor(page)).toHaveAttribute("aria-invalid", "true");
    await editor(page).press("Control+Enter");
    expect(api.sent(sqlKey)).toHaveLength(0);
    await editor(page).fill("SELECT 1");
    await expect(page.getByText("Write a query first.")).toHaveCount(0);
  });

  test("Ctrl+Enter runs the query with the row limit, and focus stays in the editor", async ({
    page,
    api,
  }) => {
    api.set(sqlKey, ok());
    await open(page);
    await typeAndRun(page, "SELECT * FROM posts");
    await expect(summary(page)).toHaveText("2 rows in 34 ms");
    expect(lastBody(api, sqlKey)).toEqual({
      sql: "SELECT * FROM posts",
      max_rows: 500,
    });
    expect(api.sent(sqlKey)[0].headers["orvano-project"]).toBe(
      sampleProject.id,
    );
    await expect(editor(page)).toBeFocused();
    await expect(editor(page)).toHaveValue("SELECT * FROM posts");
  });

  test("⌘+Enter runs the query too", async ({ page, api }) => {
    api.set(sqlKey, ok());
    await open(page);
    await editor(page).fill("SELECT 1");
    await editor(page).press("Meta+Enter");
    await expect(summary(page)).toHaveText("2 rows in 34 ms");
    expect(api.sent(sqlKey)).toHaveLength(1);
  });

  test("the button runs the query with the chosen row limit", async ({
    page,
    api,
  }) => {
    api.set(sqlKey, ok());
    await open(page);
    await editor(page).fill("TABLE posts");
    await page.getByRole("combobox", { name: "Row limit" }).click();
    await page.getByRole("option", { name: "1,000" }).click();
    await runButton(page).click();
    await expect(summary(page)).toHaveText("2 rows in 34 ms");
    expect(lastBody(api, sqlKey)).toEqual({
      sql: "TABLE posts",
      max_rows: 1000,
    });
    await expect(editor(page)).toBeFocused();
  });

  test("the text is kept per project in sessionStorage", async ({ page }) => {
    await open(page);
    await editor(page).fill("SELECT 'first project'");
    await expect
      .poll(() => saved(page, sampleProject.id))
      .toBe("SELECT 'first project'");

    await open(page, otherProject.id);
    await expect(editor(page)).toHaveValue("");
    await editor(page).fill("SELECT 'second project'");
    await expect
      .poll(() => saved(page, otherProject.id))
      .toBe("SELECT 'second project'");

    await open(page);
    await expect(editor(page)).toHaveValue("SELECT 'first project'");
  });

  test("the page works when sessionStorage throws", async ({ page, api }) => {
    await page.addInitScript(() => {
      Object.defineProperty(window, "sessionStorage", {
        get() {
          throw new Error("blocked");
        },
      });
    });
    api.set(sqlKey, ok());
    await open(page);
    await typeAndRun(page, "SELECT 1");
    await expect(summary(page)).toHaveText("2 rows in 34 ms");
  });

  test("changing the project clears the result and loads that project's text", async ({
    page,
    api,
  }) => {
    api.set(sqlKey, ok());
    await open(page, otherProject.id);
    await editor(page).fill("SELECT 'dev'");
    await expect.poll(() => saved(page, otherProject.id)).toBe("SELECT 'dev'");
    await open(page);
    await typeAndRun(page, "SELECT 'prod'");
    await expect(results(page)).toBeVisible();
    // A client side change of `?project=`, as the project switcher makes it: the router follows a history move.
    await page.evaluate((url) => {
      window.history.pushState(window.history.state, "", url);
      window.dispatchEvent(new PopStateEvent("popstate"));
    }, `/console/project/database/sql/?project=${otherProject.id}`);
    await expect(editor(page)).toHaveValue("SELECT 'dev'");
    await expect(results(page)).toHaveCount(0);
    await expect(
      page.getByText("Run a query to see its rows here."),
    ).toBeVisible();
  });
});

test.describe("running and results (spec 0039, AC-21)", () => {
  test("while running: Running…, disabled, Ctrl+Enter ignored, editor editable", async ({
    page,
    api,
  }) => {
    await open(page);
    const release = await holdSql(page);
    await typeAndRun(page, "SELECT pg_sleep(1)");
    const running = page.getByRole("button", { name: "Running…" });
    await expect(running).toBeDisabled();
    await expect(page.getByRole("button", { name: "Stop" })).toBeVisible();
    await editor(page).press("Control+Enter");
    await editor(page).press("End");
    await editor(page).pressSequentially(" -- still editable");
    await expect(editor(page)).toHaveValue(
      "SELECT pg_sleep(1) -- still editable",
    );
    release();
    await expect(summary(page)).toHaveText("2 rows in 34 ms");
    await expect(page.getByRole("button", { name: "Stop" })).toHaveCount(0);
    await expect(runButton(page)).toBeEnabled();
    expect(api.sent(sqlKey)).toHaveLength(0); // the held route answered, not the mock
  });

  test("Stop aborts the request and says Query stopped.", async ({
    page,
    api,
  }) => {
    api.set(sqlKey, ok());
    await open(page);
    await typeAndRun(page, "SELECT 1");
    await expect(results(page)).toBeVisible();
    const release = await holdSql(page);
    await typeAndRun(page, "SELECT pg_sleep(30)");
    await page.getByRole("button", { name: "Stop" }).click();
    await expect(summary(page)).toHaveText("Query stopped.");
    await expect(results(page)).toHaveCount(0);
    await expect(runButton(page)).toBeEnabled();
    await expect(editor(page)).toBeFocused();
    release();
  });

  test("leaving the page aborts a running request", async ({ page }) => {
    await open(page);
    await holdSql(page);
    const aborted = page.waitForEvent("requestfailed", (request) =>
      request.url().includes("/v1/db/default/sql"),
    );
    await typeAndRun(page, "SELECT pg_sleep(30)");
    await expect(page.getByRole("button", { name: "Stop" })).toBeVisible();
    await page
      .getByRole("navigation", { name: "Tables" })
      .getByRole("link", { name: "Migrations" })
      .click();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Migrations",
    );
    await aborted;
  });

  test("the grid: row numbers, names with types, NULL and a cut value", async ({
    page,
    api,
  }) => {
    api.set(sqlKey, ok());
    await open(page);
    await typeAndRun(page);
    const grid = results(page);
    await expect(grid).toHaveAttribute("tabindex", "0");
    const headers = grid.getByRole("columnheader");
    await expect(headers).toHaveText([
      "#Row number",
      "idinteger",
      "titletext",
      "?column?text",
    ]);
    const rows = grid.getByRole("row");
    await expect(rows).toHaveCount(3);
    const first = rows.nth(1).getByRole("cell");
    await expect(first.nth(0)).toHaveText("1");
    await expect(first.nth(2)).toHaveText("Hello");
    await expect(first.nth(3)).toHaveText("NULLnull");
    await expect(first.nth(3).locator("[aria-hidden=true]")).toHaveText("NULL");
    await expect(first.nth(3).locator(".italic")).toBeVisible();
    const second = rows.nth(2).getByRole("cell");
    await expect(second.nth(0)).toHaveText("2");
    await expect(second.nth(3)).toContainText(`${longValue.slice(0, 200)}…`);
    await expect(second.nth(3)).not.toContainText("END");
  });

  test("Show full value opens the whole value, Copy says Copied, Escape returns focus", async ({
    page,
    api,
    context,
  }) => {
    await context.grantPermissions(["clipboard-read", "clipboard-write"]);
    api.set(sqlKey, ok());
    await open(page);
    await typeAndRun(page);
    const show = results(page).getByRole("button", { name: "Show full value" });
    await show.click();
    const dialog = page.getByRole("dialog", { name: "Full value" });
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText(longValue);
    await dialog.getByRole("button", { name: "Copy" }).click();
    await expect(dialog.getByRole("status")).toHaveText("Copied");
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(
      longValue,
    );
    await page.keyboard.press("Escape");
    await expect(dialog).toHaveCount(0);
    await expect(show).toBeFocused();
  });

  test("a value with exactly 200 characters is not cut", async ({
    page,
    api,
  }) => {
    api.set(
      sqlKey,
      ok(sqlResult({ rows: [["1", "x".repeat(200), null]], row_count: 1 })),
    );
    await open(page);
    await typeAndRun(page);
    await expect(summary(page)).toHaveText("1 row in 34 ms");
    await expect(
      results(page).getByRole("button", { name: "Show full value" }),
    ).toHaveCount(0);
  });

  test("truncated rows and cut values are said", async ({ page, api }) => {
    api.set(sqlKey, ok(sqlResult({ truncated: true, values_truncated: true })));
    await open(page);
    await typeAndRun(page);
    await expect(summary(page)).toHaveText(
      "2 rows in 34 ms. Showing the first 2 rows. The query returned more. Some long values were cut at 10,000 characters.",
    );
  });

  test("no rows shows the columns and a line", async ({ page, api }) => {
    api.set(sqlKey, ok(sqlResult({ rows: [], row_count: 0, duration_ms: 3 })));
    await open(page);
    await typeAndRun(page);
    await expect(summary(page)).toHaveText("No rows in 3 ms");
    await expect(results(page).getByRole("columnheader")).toHaveCount(4);
    await expect(
      results(page).getByText("The query returned no rows."),
    ).toBeVisible();
  });
});

const refusals: [string, number, string][] = [
  ["db.sql_not_a_query", 422, "Only queries can run here"],
  ["db.sql_read_only", 422, "Writes are not allowed"],
  ["db.sql_timeout", 422, "The query took too long"],
  ["db.sql_failed", 422, "The query failed"],
  ["db.sql_busy", 429, "Too many queries are running"],
  ["db.sql_unavailable", 503, "The console cannot reach the database"],
  ["internal.error", 500, "The query could not be recorded"],
  ["db.something_new", 422, "The query could not run"],
];

test.describe("refusals (spec 0039, AC-22)", () => {
  for (const [code, status, title] of refusals) {
    test(`${code} shows "${title}" with the detail and hint`, async ({
      page,
      api,
    }) => {
      api.set(
        sqlKey,
        ok(),
        problem(status, code, `42P01: relation "nope" does not exist`, {
          hint: `Hint for ${code}.`,
        }),
      );
      await open(page);
      await typeAndRun(page);
      await expect(results(page)).toBeVisible();
      await editor(page).press("Control+Enter");
      const alert = errorBox(page);
      await expect(alert).toContainText(title);
      await expect(alert).toContainText(
        `42P01: relation "nope" does not exist`,
      );
      await expect(alert).toContainText(`Hint for ${code}.`);
      await expect(alert.locator(".font-mono")).toHaveText(
        `42P01: relation "nope" does not exist`,
      );
      // An error clears the earlier result.
      await expect(results(page)).toHaveCount(0);
      await expect(summary(page)).toHaveText("");
    });
  }

  test("a network failure says the console cannot reach Orvano", async ({
    page,
    api,
  }) => {
    api.set(sqlKey, "network");
    await open(page);
    await typeAndRun(page);
    await expect(errorBox(page)).toContainText(
      "The console cannot reach Orvano",
    );
  });

  test("a 400 shows the field errors under the editor", async ({
    page,
    api,
  }) => {
    api.set(
      sqlKey,
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "sql",
            code: "too_long",
            detail: "sql must be at most 100000 characters.",
          },
        ],
      }),
    );
    await open(page);
    await typeAndRun(page);
    await expect(editor(page)).toHaveAccessibleDescription(
      /sql must be at most 100000 characters\./,
    );
    await expect(editor(page)).toHaveAttribute("aria-invalid", "true");
    await expect(errorBox(page)).toHaveText("");
  });
});

test.describe("viewers (spec 0039, AC-23)", () => {
  test("a viewer sees the note, no editor, no panel link and sends nothing", async ({
    page,
    api,
  }) => {
    signInAs(api, "viewer");
    await page.goto(sqlPath());
    await hydrated(page);
    await expect(
      page.getByText("Only developers and admins can run SQL in the console."),
    ).toBeVisible();
    await expect(editor(page)).toHaveCount(0);
    await expect(runButton(page)).toHaveCount(0);
    await expect(
      page
        .getByRole("navigation", { name: "Tables" })
        .getByRole("link", { name: "SQL console" }),
    ).toHaveCount(0);
    expect(api.sent(sqlKey)).toHaveLength(0);
  });

  test("a developer sees the panel link", async ({ page, api }) => {
    signInAs(api, "developer");
    await page.goto(projectPath("/project/database/migrations/"));
    await hydrated(page);
    await expect(
      page
        .getByRole("navigation", { name: "Tables" })
        .getByRole("link", { name: "SQL console" }),
    ).toBeVisible();
  });
});

/** Each state of AC-23, reached from an open page. */
const states: [string, (page: Page, api: ApiMock) => Promise<void>][] = [
  ["empty", async () => {}],
  [
    "running",
    async (page) => {
      await holdSql(page);
      await typeAndRun(page);
      await expect(page.getByRole("button", { name: "Stop" })).toBeVisible();
    },
  ],
  [
    "results",
    async (page, api) => {
      api.set(sqlKey, ok());
      await typeAndRun(page);
      await expect(results(page)).toBeVisible();
    },
  ],
  [
    "truncated",
    async (page, api) => {
      api.set(
        sqlKey,
        ok(sqlResult({ truncated: true, values_truncated: true })),
      );
      await typeAndRun(page);
      await expect(summary(page)).toContainText("The query returned more.");
    },
  ],
  [
    "error",
    async (page, api) => {
      api.set(
        sqlKey,
        problem(422, "db.sql_failed", "42P01: relation does not exist"),
      );
      await typeAndRun(page);
      await expect(errorBox(page)).toContainText("The query failed");
    },
  ],
  [
    "full value dialog",
    async (page, api) => {
      api.set(sqlKey, ok());
      await typeAndRun(page);
      await results(page)
        .getByRole("button", { name: "Show full value" })
        .click();
      await expect(
        page.getByRole("dialog", { name: "Full value" }),
      ).toBeVisible();
    },
  ],
];

for (const colorScheme of ["light", "dark"] as const) {
  test.describe(`axe on the SQL console in ${colorScheme} (spec 0039, AC-23)`, () => {
    for (const [name, reach] of states) {
      test(`the ${name} state`, async ({ page, api }) => {
        await page.emulateMedia({ colorScheme });
        await open(page);
        await expect(page.locator("html")).toHaveAttribute(
          "data-theme",
          colorScheme,
        );
        await reach(page, api);
        await noViolations(page);
      });
    }

    test("the viewer state", async ({ page, api }) => {
      signInAs(api, "viewer");
      await page.emulateMedia({ colorScheme });
      await page.goto(sqlPath());
      await hydrated(page);
      await expect(
        page.getByText(
          "Only developers and admins can run SQL in the console.",
        ),
      ).toBeVisible();
      await noViolations(page);
    });
  });
}
