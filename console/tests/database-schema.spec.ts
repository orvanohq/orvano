import type { Schema } from "@orvano/management";

import {
  emptySchema,
  expect,
  problem,
  sampleMigration,
  sampleSchema,
  signedIn,
  table,
  column,
  test,
} from "./fixtures";
import {
  answerPlan,
  applyKey,
  discardKey,
  lastBody,
  plansKey,
  review,
  tablePath,
} from "./database";
import { hydrated, projectPath } from "./helpers";

const landing = projectPath("/project/database/");

test.beforeEach(({ api }) => {
  api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
});

test.describe("the Database area (spec 0034, AC-1, AC-2)", () => {
  test("the landing lists each table with its counts and who may read it", async ({
    page,
  }) => {
    await page.goto(landing);
    await hydrated(page);
    await expect(page).toHaveTitle("Database · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Database",
    );
    const rows = page.getByRole("region", { name: "Tables" }).getByRole("row");
    await expect(rows.nth(1)).toContainText("authors");
    await expect(rows.nth(1)).toContainText("No rules");
    await expect(rows.nth(2)).toContainText("posts");
    await expect(rows.nth(2)).toContainText("Read: Anyone");
    // Rows (spec 0037: empty while the default estimates hold no table), Columns, Indexes.
    await expect(rows.nth(2).getByRole("cell").nth(2)).toHaveText("5");
    await expect(rows.nth(2).getByRole("cell").nth(3)).toHaveText("2");

    const panel = page.getByRole("navigation", { name: "Tables" });
    await expect(panel.getByText("Schema version 4")).toBeVisible();
    await expect(
      panel.getByText(
        "Schema changes create a migration you can review before it runs.",
      ),
    ).toBeVisible();
    await expect(
      page
        .getByRole("navigation", { name: "Project" })
        .getByRole("link", { name: "Database" }),
    ).toHaveAttribute("aria-current", "page");
  });

  test("a table link opens its Rows tab (spec 0037), and the tabs switch with aria-current", async ({
    page,
  }) => {
    await page.goto(landing);
    await hydrated(page);
    await page
      .getByRole("region", { name: "Tables" })
      .getByRole("link", { name: "posts" })
      .click();
    await expect(page).toHaveURL(/\/database\/\?project=.*&table=posts$/);
    await expect(page).toHaveTitle("Database · Orvano");
    const panel = page.getByRole("navigation", { name: "Tables" });
    await expect(panel.getByRole("link", { name: "posts" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    const tabs = page.getByRole("navigation", { name: "Table pages" });
    await expect(tabs.getByRole("link", { name: "Rows" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    await tabs.getByRole("link", { name: "Schema" }).click();
    await expect(page).toHaveURL(
      /\/database\/schema\/\?project=.*&table=posts$/,
    );
    await expect(page).toHaveTitle("Table schema · Orvano");
    await expect(tabs.getByRole("link", { name: "Schema" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    await tabs.getByRole("link", { name: "Permissions" }).click();
    await expect(page).toHaveURL(/\/database\/permissions\/.*table=posts$/);
    await expect(page).toHaveTitle("Table permissions · Orvano");
    await expect(
      tabs.getByRole("link", { name: "Permissions" }),
    ).toHaveAttribute("aria-current", "page");
    await expect(
      page
        .getByRole("navigation", { name: "Project" })
        .getByRole("link", { name: "Database" }),
    ).toHaveAttribute("aria-current", "page");
  });

  test("no tables shows the empty state and No migrations yet", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: emptySchema });
    await page.goto(landing);
    await hydrated(page);
    await expect(page.getByText("No tables yet").first()).toBeVisible();
    await expect(
      page.getByRole("main").getByRole("button", { name: "New table" }),
    ).toHaveCount(1);
    // The panel's own button sits in its column, outside main (spec 0074, AC-21).
    await expect(
      page
        .getByRole("navigation", { name: "Tables" })
        .getByRole("button", { name: "New table" }),
    ).toHaveCount(1);
    await expect(
      page
        .getByRole("navigation", { name: "Tables" })
        .getByText("No migrations yet"),
    ).toBeVisible();
  });

  test("a table page with no table goes to the landing page", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/database/schema/"));
    await expect(page).toHaveURL(/\/project\/database\/\?project=prj_/);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Database",
    );
  });

  test("an unknown table shows Table not found with a way back", async ({
    page,
  }) => {
    await page.goto(tablePath("indexes", "nope"));
    await hydrated(page);
    await expect(page.getByText("Table not found")).toBeVisible();
    await page.getByRole("link", { name: "See all tables" }).click();
    await expect(page).toHaveURL(/\/project\/database\/\?project=prj_/);
  });

  test("a failed schema read offers Try again", async ({ page, api }) => {
    api.set(
      "GET /v1/db/default/schema",
      problem(503, "service.unavailable", "The database is not ready."),
      { status: 200, body: sampleSchema },
    );
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Try again" }).first().click();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("posts");
  });
});

test.describe("the Schema tab (AC-3 to AC-5)", () => {
  test("shows the system columns first, then each column's type, default and unique", async ({
    page,
  }) => {
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("posts");
    const rows = page
      .getByRole("region", { name: "Columns of posts" })
      .getByRole("row");
    await expect(rows).toHaveCount(10);
    await expect(rows.nth(1)).toContainText("id");
    await expect(rows.nth(1)).toContainText("System");
    await expect(rows.nth(1)).toContainText("uuid");
    await expect(rows.nth(2)).toContainText("datetime");
    await expect(rows.nth(5)).toContainText('"Untitled"');
    await expect(rows.nth(5)).toContainText("Required");
    await expect(rows.nth(6)).toContainText("draft, published");
    await expect(rows.nth(7)).toContainText("relation → authors");
    await expect(rows.nth(7)).toContainText("on delete set null");
    await expect(rows.nth(9)).toContainText("Unique");
    await expect(
      rows.nth(1).getByRole("button", { name: /Actions for column/ }),
    ).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: "Actions for column title" }),
    ).toBeVisible();
  });

  test("Add column checks fields, plans, reviews and applies", async ({
    page,
    api,
  }) => {
    answerPlan(api);
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    const add = page.getByRole("button", { name: "Add column" });
    await add.click();
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await dialog.getByLabel("Name").fill("owner_id");
    await dialog.getByRole("button", { name: "Review change" }).click();
    await expect(dialog.getByLabel("Name")).toHaveAttribute(
      "aria-invalid",
      "true",
    );
    expect(api.sent(plansKey)).toHaveLength(0);

    await dialog.getByLabel("Name").fill("subtitle");
    await dialog.getByRole("button", { name: "Review change" }).click();

    const r = review(page);
    await expect(r).toBeVisible();
    await expect(dialog).toHaveCount(0);
    expect(lastBody(api, plansKey)).toMatchObject({
      description: "Add column posts.subtitle",
      operations: [
        {
          type: "add_column",
          table: "posts",
          column: "subtitle",
          column_type: "text",
          required: false,
          unique: false,
        },
      ],
    });
    await expect(r.getByText("Add column posts.subtitle: text")).toBeVisible();
    await expect(
      r.getByRole("region", { name: "SQL statements" }),
    ).toContainText('ADD COLUMN "subtitle" text');

    await r.getByRole("button", { name: "Apply" }).click();
    await expect(r).toHaveCount(0);
    expect(lastBody(api, applyKey(sampleMigration().id))).toEqual({});
    await expect(page.getByText("Applied. Schema version 5.")).toBeVisible();
    await expect(add).toBeFocused();
    // The schema is read again after the apply.
    await expect
      .poll(() => api.sent("GET /v1/db/default/schema").length)
      .toBeGreaterThan(1);
  });

  test("a default that does not parse as its type is refused on the field", async ({
    page,
    api,
  }) => {
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add column" }).click();
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await dialog.getByLabel("Name").fill("views");
    await dialog.getByRole("combobox", { name: "Type" }).click();
    await page.getByRole("option", { name: "Integer" }).click();
    await dialog.getByLabel("Default").fill("ten");
    await dialog.getByRole("button", { name: "Review change" }).click();
    await expect(dialog.getByLabel("Default")).toHaveAttribute(
      "aria-invalid",
      "true",
    );
    await expect(dialog.getByLabel("Default")).toBeFocused();
    expect(api.sent(plansKey)).toHaveLength(0);
  });

  test("Cancel in the review discards the plan and gives focus back", async ({
    page,
    api,
  }) => {
    answerPlan(api);
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    const add = page.getByRole("button", { name: "Add column" });
    await add.click();
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await dialog.getByLabel("Name").fill("subtitle");
    await dialog.getByRole("button", { name: "Review change" }).click();
    await review(page).getByRole("button", { name: "Cancel" }).click();
    await expect(review(page)).toHaveCount(0);
    await expect
      .poll(() => api.sent(discardKey(sampleMigration().id)).length)
      .toBe(1);
    await expect(add).toBeFocused();
  });

  test("Edit sends a rename and the changed fields as one migration", async ({
    page,
    api,
  }) => {
    answerPlan(api);
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page
      .getByRole("button", { name: "Actions for column title" })
      .click();
    await page.getByRole("menuitem", { name: "Edit" }).click();
    const dialog = page.getByRole("dialog", {
      name: "Edit column posts.title",
    });
    const save = dialog.getByRole("button", { name: "Save" });
    await expect(save).toBeDisabled();
    await expect(dialog.getByText(/Indexes tab/)).toBeVisible();
    await dialog.getByLabel("Name").fill("headline");
    await dialog.getByRole("checkbox", { name: "Required" }).click();
    await save.click();
    await expect(review(page)).toBeVisible();
    expect(lastBody(api, plansKey)).toMatchObject({
      description: "Change column posts.title",
      operations: [
        {
          type: "rename_column",
          table: "posts",
          column: "title",
          new_name: "headline",
        },
        {
          type: "alter_column",
          table: "posts",
          column: "headline",
          required: false,
        },
      ],
    });
  });

  test("Drop asks for the typed name; Test run sends it as a dry run", async ({
    page,
    api,
  }) => {
    const plan = sampleMigration({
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
    answerPlan(api, plan);
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Actions for column slug" }).click();
    await page.getByRole("menuitem", { name: "Drop" }).click();
    const r = review(page);
    await expect(r).toBeVisible();
    expect(lastBody(api, plansKey)).toMatchObject({
      description: "Drop column posts.slug",
      operations: [{ type: "drop_column", table: "posts", column: "slug" }],
    });
    await expect(r.getByText("Destructive").first()).toBeVisible();
    await expect(
      r.getByText("Every value in posts.slug is deleted."),
    ).toBeVisible();

    const apply = r.getByRole("button", { name: "Apply" });
    const typed = r.getByLabel("Type posts.slug to confirm");
    await expect(apply).toBeDisabled();
    await typed.fill("posts.Slug");
    await expect(apply).toBeDisabled();

    api.set(applyKey(plan.id), {
      status: 200,
      body: {
        dry_run: true,
        status: 200,
        result: { ...plan, status: "applied", version: 5 },
        effects: { sql: plan.sql },
      },
    });
    await r.getByRole("button", { name: "Test run" }).click();
    await expect(
      r.getByText("Test run passed. Every statement ran and was rolled back."),
    ).toBeVisible();
    const test = api.sent(applyKey(plan.id))[0];
    expect(test.headers["orvano-dry-run"]).toBe("true");
    expect(test.body).toEqual({ confirm: ["posts.slug"] });
    await expect(r).toBeVisible();

    api.set(applyKey(plan.id), {
      status: 200,
      body: { ...plan, status: "applied", version: 5 },
    });
    await typed.fill("posts.slug");
    await apply.click();
    await expect(r).toHaveCount(0);
    expect(lastBody(api, applyKey(plan.id))).toEqual({
      confirm: ["posts.slug"],
    });
    expect(
      api.sent(applyKey(plan.id))[1].headers["orvano-dry-run"],
    ).toBeUndefined();
  });
});

test.describe("apply failures (AC-12)", () => {
  async function openReview(
    page: import("@playwright/test").Page,
  ): Promise<void> {
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add column" }).click();
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await dialog.getByLabel("Name").fill("subtitle");
    await dialog.getByRole("button", { name: "Review change" }).click();
    await expect(review(page)).toBeVisible();
  }

  test("a failed statement is named and marked, and the plan stays", async ({
    page,
    api,
  }) => {
    const plan = sampleMigration({
      sql: ["SELECT 1", 'CREATE UNIQUE INDEX "x" ON "posts" ("slug")'],
    });
    answerPlan(api, plan);
    api.set(
      applyKey(plan.id),
      problem(422, "db.migration_failed", "A statement failed.", {
        errors: [
          {
            in: "body",
            field: "sql[1]",
            code: "23505",
            detail: "could not create unique index",
          },
        ],
      }),
    );
    await openReview(page);
    const r = review(page);
    await r.getByRole("button", { name: "Apply" }).click();
    await expect(
      r.getByText("Statement 2 failed. Nothing changed."),
    ).toBeVisible();
    await expect(r.getByText("could not create unique index")).toBeVisible();
    await expect(r.getByText("23505")).toBeVisible();
    await expect(
      r
        .getByRole("region", { name: "SQL statements" })
        .getByText("Failed", { exact: true }),
    ).toBeVisible();
    await expect(r.getByRole("button", { name: "Apply" })).toBeEnabled();
  });

  test("a stale plan offers Plan again, which replaces it and discards the old one", async ({
    page,
    api,
  }) => {
    const first = sampleMigration();
    const second = sampleMigration({
      id: "mig_01jf8k2m4q0000000000000002" as typeof first.id,
      base_version: 5,
    });
    answerPlan(api, first);
    api.set(
      applyKey(first.id),
      problem(409, "db.plan_stale", "The schema changed since this plan."),
    );
    await openReview(page);
    const r = review(page);
    await r.getByRole("button", { name: "Apply" }).click();
    await expect(
      r.getByText("The schema changed since this plan."),
    ).toBeVisible();
    await expect(r.getByRole("button", { name: "Apply" })).toHaveCount(0);

    api.set(plansKey, { status: 201, body: second });
    await r.getByRole("button", { name: "Plan again" }).click();
    await expect(r.getByRole("button", { name: "Apply" })).toBeVisible();
    expect(api.sent(plansKey)).toHaveLength(2);
    expect(api.sent(plansKey)[1].body).toEqual(api.sent(plansKey)[0].body);
    await expect.poll(() => api.sent(discardKey(first.id)).length).toBe(1);
  });

  test("while Apply runs, Cancel, Escape and the overlay keep the review open", async ({
    page,
    api,
  }) => {
    answerPlan(api);
    let release = (): void => {};
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    await page.route("**/v1/db/default/migrations/*/apply", async (route) => {
      await held;
      await route.fallback();
    });
    await openReview(page);
    await review(page).getByRole("button", { name: "Apply" }).click();
    await expect(
      review(page).getByRole("button", { name: "Cancel" }),
    ).toBeDisabled();
    await page.keyboard.press("Escape");
    await page.mouse.click(5, 5);
    await expect(review(page)).toBeVisible();
    release();
    await expect(page.getByText("Applied. Schema version 5.")).toBeVisible();
    await expect(review(page)).toHaveCount(0);
  });

  test("another change running says when to try again", async ({
    page,
    api,
  }) => {
    answerPlan(api);
    api.set(
      applyKey(sampleMigration().id),
      problem(
        409,
        "db.apply_in_progress",
        "Another migration is running.",
        {},
        { "Retry-After": "5" },
      ),
    );
    await openReview(page);
    await review(page).getByRole("button", { name: "Apply" }).click();
    await expect(
      review(page).getByText("Try again in 5 seconds."),
    ).toBeVisible();
  });

  test("a plan applied elsewhere closes the review with a notice", async ({
    page,
    api,
  }) => {
    answerPlan(api);
    api.set(
      applyKey(sampleMigration().id),
      problem(409, "db.migration_not_planned", "Already applied."),
    );
    await openReview(page);
    await review(page).getByRole("button", { name: "Apply" }).click();
    await expect(review(page)).toHaveCount(0);
    await expect(
      page.getByText("That plan was applied or discarded elsewhere."),
    ).toBeVisible();
  });
});

test.describe("tables (AC-6) and plan errors (AC-13)", () => {
  test("New table plans create_table and one add_column per column", async ({
    page,
    api,
  }) => {
    answerPlan(api);
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Tables" })
      .getByRole("button", { name: "New table" })
      .click();
    const dialog = page.getByRole("dialog", { name: "New table" });
    await dialog.getByLabel("Table name").fill("comments");
    await dialog.getByRole("button", { name: "Add a column" }).click();
    await dialog.getByLabel("Name", { exact: true }).fill("body");
    await dialog.getByRole("button", { name: "Review change" }).click();
    await expect(review(page)).toBeVisible();
    expect(lastBody(api, plansKey)).toMatchObject({
      description: "Create table comments",
      operations: [
        { type: "create_table", table: "comments" },
        {
          type: "add_column",
          table: "comments",
          column: "body",
          column_type: "text",
        },
      ],
    });
  });

  test("a field error lands on the New table dialog's second column; the rest is listed", async ({
    page,
    api,
  }) => {
    api.set(
      plansKey,
      problem(422, "db.migration_invalid", "The migration is not valid.", {
        errors: [
          {
            in: "body",
            field: "operations[2].default",
            code: "invalid_default",
            detail: "The default does not fit the column.",
          },
          {
            in: "body",
            field: "operations[0]",
            code: "limit_reached",
            detail: "This project has 200 tables already.",
          },
        ],
      }),
    );
    await page.goto(landing);
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Tables" })
      .getByRole("button", { name: "New table" })
      .click();
    const dialog = page.getByRole("dialog", { name: "New table" });
    await dialog.getByLabel("Table name").fill("comments");
    await dialog.getByRole("button", { name: "Add a column" }).click();
    await dialog.getByRole("button", { name: "Add a column" }).click();
    const names = dialog.getByLabel("Name", { exact: true });
    await names.nth(0).fill("body");
    await names.nth(1).fill("rank");
    await dialog.getByRole("button", { name: "Review change" }).click();
    await expect(
      dialog.getByText("The default does not fit the column."),
    ).toBeVisible();
    await expect(
      dialog.getByLabel("Default", { exact: true }).nth(1),
    ).toHaveAttribute("aria-invalid", "true");
    await expect(
      dialog.getByText("This project has 200 tables already."),
    ).toBeVisible();
    await expect(review(page)).toHaveCount(0);
  });

  test("Rename table moves the address to the new name on the same tab", async ({
    page,
    api,
  }) => {
    const plan = sampleMigration({
      description: "Rename table posts to articles",
      operations: [
        { type: "rename_table", table: "posts", new_name: "articles" },
      ],
    });
    answerPlan(api, plan);
    await page.goto(tablePath("indexes", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Table actions" }).click();
    await page.getByRole("menuitem", { name: "Rename table" }).click();
    const dialog = page.getByRole("dialog", { name: "Rename posts" });
    await dialog.getByLabel("New name").fill("articles");
    await dialog.getByRole("button", { name: "Review change" }).click();
    expect(lastBody(api, plansKey)).toMatchObject({
      description: "Rename table posts to articles",
    });
    const renamed: Schema = {
      ...sampleSchema,
      version: 5,
      tables: sampleSchema.tables.map((t) =>
        t.name === "posts" ? { ...t, name: "articles" } : t,
      ),
    };
    api.set("GET /v1/db/default/schema", { status: 200, body: renamed });
    await review(page).getByRole("button", { name: "Apply" }).click();
    await expect(page).toHaveURL(/\/database\/indexes\/.*table=articles$/);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "articles",
    );
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  });

  test("Drop table lands on the landing page after apply", async ({
    page,
    api,
  }) => {
    const plan = sampleMigration({
      description: "Drop table authors",
      operations: [{ type: "drop_table", table: "authors" }],
      confirm: ["authors"],
      destructive: true,
    });
    answerPlan(api, plan);
    await page.goto(tablePath("schema", "authors"));
    await hydrated(page);
    await page.getByRole("button", { name: "Table actions" }).click();
    await page.getByRole("menuitem", { name: "Drop table" }).click();
    const r = review(page);
    await r.getByLabel("Type authors to confirm").fill("authors");
    api.set("GET /v1/db/default/schema", {
      status: 200,
      body: {
        ...sampleSchema,
        version: 5,
        tables: sampleSchema.tables.filter((t) => t.name !== "authors"),
      },
    });
    await r.getByRole("button", { name: "Apply" }).click();
    await expect(page).toHaveURL(/\/project\/database\/\?project=prj_/);
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  });

  test("a drop refused by a relation shows its entries in the page alert", async ({
    page,
    api,
  }) => {
    api.set(
      plansKey,
      problem(422, "db.migration_invalid", "The migration is not valid.", {
        errors: [
          {
            in: "body",
            field: "operations[0].table",
            code: "referenced",
            detail: "posts.author_id points at authors.",
          },
        ],
      }),
    );
    await page.goto(tablePath("schema", "authors"));
    await hydrated(page);
    await page.getByRole("button", { name: "Table actions" }).click();
    await page.getByRole("menuitem", { name: "Drop table" }).click();
    const alert = page.getByRole("alert").filter({
      hasText: "posts.author_id points at authors.",
    });
    await expect(alert).toBeVisible();
    await alert.getByRole("button", { name: "Dismiss" }).click();
    await expect(alert).toHaveCount(0);
  });

  test("the plan limit links to the planned migrations", async ({
    page,
    api,
  }) => {
    api.set(
      plansKey,
      problem(409, "db.limit_reached", "This project has 100 open plans."),
    );
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Actions for column slug" }).click();
    await page.getByRole("menuitem", { name: "Drop" }).click();
    const link = page.getByRole("link", { name: "See the planned migrations" });
    await expect(link).toBeVisible();
    await link.click();
    await expect(page).toHaveURL(/\/database\/migrations\/.*status=planned/);
  });
});

test.describe("roles (AC-16)", () => {
  test("a viewer reads the schema with no change controls", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/db/default/schema", {
      status: 200,
      body: {
        ...sampleSchema,
        tables: [
          ...sampleSchema.tables,
          table("tags", [column("label", "text")]),
        ],
      },
    });
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await expect(
      page.getByText(
        "You have read access. Developers and admins change the schema.",
      ),
    ).toBeVisible();
    for (const name of [
      "Add column",
      "Table actions",
      "New table",
      "Actions for column title",
    ]) {
      await expect(page.getByRole("button", { name })).toHaveCount(0);
    }
  });
});
