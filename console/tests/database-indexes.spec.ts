import {
  expect,
  sampleMigration,
  sampleSchema,
  signedIn,
  test,
} from "./fixtures";
import { answerPlan, lastBody, plansKey, review, tablePath } from "./database";
import { hydrated } from "./helpers";

test.beforeEach(({ api }) => {
  api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
});

test.describe("the Indexes tab (spec 0034, AC-7)", () => {
  test("lists each index; a system index has a badge and no Drop", async ({
    page,
  }) => {
    await page.goto(tablePath("indexes", "posts"));
    await hydrated(page);
    await expect(page).toHaveTitle("Table indexes · Orvano");
    const rows = page
      .getByRole("region", { name: "Indexes of posts" })
      .getByRole("row");
    await expect(rows).toHaveCount(3);
    await expect(rows.nth(1)).toContainText("posts_pkey");
    await expect(rows.nth(1)).toContainText("System");
    await expect(rows.nth(1)).toContainText("Unique");
    await expect(rows.nth(1).getByRole("button")).toHaveCount(0);
    await expect(
      rows.nth(2).getByRole("button", { name: "Drop index posts_slug_key" }),
    ).toBeVisible();
  });

  test("Add index takes columns in order, never a json column or one twice", async ({
    page,
    api,
  }) => {
    answerPlan(api);
    await page.goto(tablePath("indexes", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add index" }).click();
    const dialog = page.getByRole("dialog", { name: "Add index on posts" });

    await dialog.getByRole("combobox", { name: "Column 1" }).click();
    await expect(page.getByRole("option", { name: "meta" })).toHaveCount(0);
    await expect(
      page.getByRole("option", { name: "created_at" }),
    ).toBeVisible();
    await page.getByRole("option", { name: "author_id" }).click();

    await dialog.getByRole("button", { name: "Add a column" }).click();
    await dialog.getByRole("combobox", { name: "Column 2" }).click();
    await page.getByRole("option", { name: "author_id" }).click();
    await dialog.getByRole("button", { name: "Review change" }).click();
    await expect(
      dialog.getByText("This column is already in the index."),
    ).toBeVisible();
    expect(api.sent(plansKey)).toHaveLength(0);

    await dialog.getByRole("combobox", { name: "Column 2" }).click();
    await page.getByRole("option", { name: "created_at" }).click();
    await dialog.getByRole("checkbox", { name: "Unique" }).click();
    await dialog.getByRole("button", { name: "Review change" }).click();
    await expect(review(page)).toBeVisible();
    expect(lastBody(api, plansKey)).toEqual({
      description: "Add index on posts (author_id, created_at)",
      operations: [
        {
          type: "create_index",
          table: "posts",
          columns: ["author_id", "created_at"],
          unique: true,
        },
      ],
    });
  });

  test("Drop plans drop_index from the button", async ({ page, api }) => {
    answerPlan(
      api,
      sampleMigration({
        description: "Drop index posts_slug_key",
        operations: [
          { type: "drop_index", table: "posts", index: "posts_slug_key" },
        ],
      }),
    );
    await page.goto(tablePath("indexes", "posts"));
    await hydrated(page);
    await page
      .getByRole("button", { name: "Drop index posts_slug_key" })
      .click();
    await expect(review(page)).toBeVisible();
    expect(lastBody(api, plansKey)).toEqual({
      description: "Drop index posts_slug_key",
      operations: [
        { type: "drop_index", table: "posts", index: "posts_slug_key" },
      ],
    });
    await expect(
      review(page).getByText("Drop index posts_slug_key", { exact: true }),
    ).toBeVisible();
  });

  test("a viewer has no Add index or Drop", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.goto(tablePath("indexes", "posts"));
    await hydrated(page);
    await expect(page.getByRole("button", { name: "Add index" })).toHaveCount(
      0,
    );
    await expect(
      page.getByRole("button", { name: "Drop index posts_slug_key" }),
    ).toHaveCount(0);
  });
});
