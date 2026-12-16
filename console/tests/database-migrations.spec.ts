import type { MigrationId } from "@orvano/management";

import {
  appliedMigration,
  expect,
  page as listPage,
  problem,
  sampleMigration,
  sampleSchema,
  signedIn,
  test,
} from "./fixtures";
import {
  applyKey,
  discardKey,
  lastBody,
  migrationsPath,
  plansKey,
  review,
} from "./database";
import { hydrated } from "./helpers";

const id = (n: number) => `mig_01jf8k2m4q000000000000000${n}` as MigrationId;

const applied = appliedMigration({
  id: id(1),
  description: "Create table posts",
  tables: ["posts"],
});
const planned = sampleMigration({
  id: id(2),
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
  planned_by: {
    type: "agent",
    id: "agt_01jf8k2m4q0000000000000000",
    name: "Shaper",
  },
});
const stale = sampleMigration({
  id: id(3),
  description: "Add column posts.subtitle",
  stale: true,
});
const rules = sampleMigration({
  id: id(4),
  description: "Set rules on posts",
  status: "expired",
  operations: [{ type: "set_rules", table: "posts", rules: { read: ["any"] } }],
});

test.beforeEach(({ api }) => {
  api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
  api.set("GET /v1/db/default/migrations", {
    status: 200,
    body: listPage([planned, stale, rules, applied]),
  });
});

test.describe("the Migrations page (spec 0034, AC-14)", () => {
  test("lists migrations with their status, who and when", async ({ page }) => {
    await page.goto(migrationsPath());
    await hydrated(page);
    await expect(page).toHaveTitle("Migrations · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Migrations",
    );
    await expect(
      page
        .getByRole("navigation", { name: "Tables" })
        .getByRole("link", { name: "Migrations" }),
    ).toHaveAttribute("aria-current", "page");
    const rows = page
      .getByRole("region", { name: "Migrations" })
      .getByRole("row");
    await expect(rows).toHaveCount(5);
    await expect(rows.nth(1)).toContainText("Not applied");
    await expect(rows.nth(1)).toContainText("Planned");
    await expect(rows.nth(1)).toContainText("Destructive");
    await expect(rows.nth(1)).toContainText("Agent");
    await expect(rows.nth(1)).toContainText("Shaper");
    await expect(rows.nth(2)).toContainText("Stale");
    await expect(rows.nth(3)).toContainText("Expired");
    await expect(rows.nth(4)).toContainText("Applied");
    await expect(rows.nth(4).getByRole("cell").first()).toHaveText("5");
  });

  test("the status filter lives in the address and is sent to the API", async ({
    page,
    api,
  }) => {
    await page.goto(migrationsPath());
    await hydrated(page);
    const filters = page.getByRole("navigation", { name: "Filter by status" });
    await expect(filters.getByRole("link", { name: "All" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    api.set("GET /v1/db/default/migrations", {
      status: 200,
      body: listPage([]),
    });
    await filters.getByRole("link", { name: "Planned" }).click();
    await expect(page).toHaveURL(/status=planned/);
    await expect(page.getByText("No migrations match")).toBeVisible();
    const sent = api.sent("GET /v1/db/default/migrations");
    expect(sent[sent.length - 1].search).toContain("status=planned");
    await page.getByRole("link", { name: "Show all" }).click();
    await expect(page).not.toHaveURL(/status=/);
  });

  test("an unknown status reads as All", async ({ page, api }) => {
    await page.goto(migrationsPath("&status=nope"));
    await hydrated(page);
    await expect(
      page
        .getByRole("navigation", { name: "Filter by status" })
        .getByRole("link", { name: "All" }),
    ).toHaveAttribute("aria-current", "page");
    expect(api.sent("GET /v1/db/default/migrations")[0].search).not.toContain(
      "status",
    );
  });

  test("Load more asks for the next page", async ({ page, api }) => {
    api.set(
      "GET /v1/db/default/migrations",
      { status: 200, body: listPage([planned], "cursor-2") },
      { status: 200, body: listPage([applied]) },
    );
    await page.goto(migrationsPath());
    await hydrated(page);
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(page.getByText("Create table posts")).toBeVisible();
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    expect(api.sent("GET /v1/db/default/migrations")[1].search).toContain(
      "cursor=cursor-2",
    );
  });

  test("no migrations shows the empty state", async ({ page, api }) => {
    api.set("GET /v1/db/default/migrations", {
      status: 200,
      body: listPage([]),
    });
    await page.goto(migrationsPath());
    await hydrated(page);
    await expect(
      page.getByRole("main").getByText("No migrations yet").first(),
    ).toBeVisible();
  });
});

test.describe("the migration sheet (AC-15)", () => {
  test("a row opens the sheet by address; closing returns focus to the row", async ({
    page,
  }) => {
    await page.goto(migrationsPath());
    await hydrated(page);
    const link = page.getByRole("link", { name: "Create table posts" });
    await link.click();
    await expect(page).toHaveURL(new RegExp(`migration=${applied.id}`));
    const sheet = page.getByRole("dialog", { name: "Migration" });
    await expect(
      sheet.getByText("Applied", { exact: true }).first(),
    ).toBeVisible();
    await expect(
      sheet.getByRole("region", { name: "SQL statements" }),
    ).toBeVisible();
    await expect(sheet.getByRole("button", { name: "Apply" })).toHaveCount(0);
    await expect(sheet.getByRole("button", { name: "Discard" })).toHaveCount(0);
    await page.keyboard.press("Escape");
    await expect(page).not.toHaveURL(/migration=/);
    await expect(link).toBeFocused();
  });

  test("Apply from the sheet opens the review with the names to type", async ({
    page,
    api,
  }) => {
    api.set(applyKey(planned.id), {
      status: 200,
      body: { ...planned, status: "applied", version: 5 },
    });
    await page.goto(migrationsPath(`&migration=${planned.id}`));
    await hydrated(page);
    const sheet = page.getByRole("dialog", { name: "Migration" });
    await expect(
      sheet.getByText("Every value in posts.slug is deleted."),
    ).toBeVisible();
    await sheet.getByRole("button", { name: "Apply" }).click();
    const r = review(page);
    await expect(r).toBeVisible();
    await r.getByLabel("Type posts.slug to confirm").fill("posts.slug");
    await r.getByRole("button", { name: "Apply" }).click();
    await expect(r).toHaveCount(0);
    expect(lastBody(api, applyKey(planned.id))).toEqual({
      confirm: ["posts.slug"],
    });
    await expect(page.getByText("Applied. Schema version 5.")).toBeVisible();
  });

  test("Cancel on a plan from the history does not discard it", async ({
    page,
    api,
  }) => {
    await page.goto(migrationsPath(`&migration=${planned.id}`));
    await hydrated(page);
    await page
      .getByRole("dialog", { name: "Migration" })
      .getByRole("button", { name: "Apply" })
      .click();
    await review(page).getByRole("button", { name: "Cancel" }).click();
    await expect(review(page)).toHaveCount(0);
    expect(api.sent(discardKey(planned.id))).toHaveLength(0);
  });

  test("Discard asks first, then removes the plan and closes the sheet", async ({
    page,
    api,
  }) => {
    api.set(discardKey(planned.id), { status: 204 });
    await page.goto(migrationsPath(`&migration=${planned.id}`));
    await hydrated(page);
    await page
      .getByRole("dialog", { name: "Migration" })
      .getByRole("button", { name: "Discard" })
      .click();
    await page
      .getByRole("dialog", { name: "Discard this plan?" })
      .getByRole("button", { name: "Discard plan" })
      .click();
    await expect(page).not.toHaveURL(/migration=/);
    expect(api.sent(discardKey(planned.id))).toHaveLength(1);
  });

  test("a stale plan offers Plan again with its stored operations and keeps the old one", async ({
    page,
    api,
  }) => {
    const fresh = sampleMigration({ id: id(5), base_version: 5 });
    api.set(plansKey, { status: 201, body: fresh });
    await page.goto(migrationsPath(`&migration=${stale.id}`));
    await hydrated(page);
    const sheet = page.getByRole("dialog", { name: "Migration" });
    await expect(sheet.getByText("Stale", { exact: true })).toBeVisible();
    await expect(sheet.getByRole("button", { name: "Apply" })).toHaveCount(0);
    await sheet.getByRole("button", { name: "Plan again" }).click();
    await expect(review(page)).toBeVisible();
    expect(lastBody(api, plansKey)).toEqual({
      description: stale.description,
      operations: stale.operations,
    });
    expect(api.sent(discardKey(stale.id))).toHaveLength(0);
  });

  test("an expired set_rules plan is not offered Plan again", async ({
    page,
  }) => {
    await page.goto(migrationsPath(`&migration=${rules.id}`));
    await hydrated(page);
    const sheet = page.getByRole("dialog", { name: "Migration" });
    await expect(sheet.getByRole("button", { name: "Plan again" })).toHaveCount(
      0,
    );
    await expect(sheet.getByText(/Permissions tab/)).toBeVisible();
    await expect(sheet.getByRole("button", { name: "Discard" })).toBeVisible();
  });

  test("an unknown or malformed ID shows Migration not found", async ({
    page,
    api,
  }) => {
    api.set(
      `GET /v1/db/default/migrations/${id(9)}`,
      problem(404, "db.migration_not_found", "No such migration."),
    );
    await page.goto(migrationsPath(`&migration=${id(9)}`));
    await hydrated(page);
    await expect(
      page
        .getByRole("dialog", { name: "Migration" })
        .getByText(/Migration not found/),
    ).toBeVisible();
    await page.goto(migrationsPath("&migration=nope"));
    await expect(
      page
        .getByRole("dialog", { name: "Migration" })
        .getByText(/Migration not found/),
    ).toBeVisible();
  });

  test("a viewer reads the sheet with no Apply or Discard", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.goto(migrationsPath(`&migration=${planned.id}`));
    await hydrated(page);
    const sheet = page.getByRole("dialog", { name: "Migration" });
    await expect(
      sheet.getByText("Every value in posts.slug is deleted."),
    ).toBeVisible();
    await expect(sheet.getByRole("button", { name: "Apply" })).toHaveCount(0);
    await expect(sheet.getByRole("button", { name: "Discard" })).toHaveCount(0);
  });
});
