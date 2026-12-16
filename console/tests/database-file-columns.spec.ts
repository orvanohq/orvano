import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { Schema } from "@orvano/management";

import {
  column,
  expect,
  page as listPage,
  sampleMigration,
  table,
  test,
  type ApiMock,
} from "./fixtures";
import { answerPlan, lastBody, plansKey, review, tablePath } from "./database";
import { hydrated } from "./helpers";
import {
  answerRecipes,
  deleteKey,
  recipe,
  rid,
  rowKey,
  rowsPath,
  rowsSchema,
  updateKey,
} from "./rows";

// Spec 0051, AC-17: file cells, the file field, the column forms and the delete notes.

const fileA = "fil_01jd8x3k9m2n4p5q6r7s8t9v0w";
const fileB = "fil_01jd8x3k9m2n4p5q6r7s8t9v1a";
const signed = `https://api.example.com/v1/storage/files/prj/photos/${fileA}?expires=1765200000&signature=abc`;

/** `recipes` with its `photo` column in `photos`, deleting its file with the row. */
const fileSchema: Schema = {
  ...rowsSchema,
  tables: rowsSchema.tables.map((t) =>
    t.name !== "recipes"
      ? t
      : {
          ...t,
          columns: t.columns.map((c) =>
            c.name === "photo"
              ? { ...c, bucket: "photos", on_row_delete: "delete" }
              : c,
          ),
        },
  ),
};

/** Two recipes: one whose photo answers a link, one whose photo answers none. */
function answerPhotos(api: ApiMock) {
  answerRecipes(api, [
    recipe(1, {
      photo: {
        id: fileA,
        url: signed,
        expires_at: "2026-12-08T10:05:00.000000Z",
      },
    }),
    recipe(2, { photo: { id: fileB, url: null, expires_at: null } }),
  ]);
  api.set("GET /v1/db/default/schema", { status: 200, body: fileSchema });
}

/** A schema with `posts` holding a file column `cover` in `covers`, kept on row delete. */
const postsSchema: Schema = {
  version: 4,
  updated_at: "2026-12-08T09:00:00.000000Z",
  tables: [
    table("posts", [
      column("title", "text", { required: true }),
      column("cover", "file", { bucket: "covers", on_row_delete: "keep" }),
    ]),
  ],
};

function answerBuckets(api: ApiMock, names: string[]) {
  api.set("GET /v1/storage/buckets", {
    status: 200,
    body: listPage(names.map((name) => ({ name }))),
  });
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

test.describe("file cells (AC-17)", () => {
  test("a cell shows the file ID and Open in a new tab only when the row answered a link", async ({
    page,
    api,
  }) => {
    answerPhotos(api);
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    const rows = page.getByRole("row");
    await expect(rows.filter({ hasText: fileA })).toHaveCount(1);
    const open = page.getByRole("link", {
      name: "Open the photo file in a new tab",
    });
    await expect(open).toHaveCount(1);
    await expect(open).toHaveAttribute("href", signed);
    await expect(open).toHaveAttribute("target", "_blank");
    await expect(open).toHaveAttribute("rel", "noopener noreferrer");
    const second = rows.filter({ hasText: fileB });
    await expect(second.getByText("No link")).toBeVisible();
    await expect(second.getByRole("link")).toHaveCount(0);
  });

  test("the sheet edits a file cell as its fil_ ID and refuses other text", async ({
    page,
    api,
  }) => {
    answerPhotos(api);
    const first = recipe(1, {
      photo: {
        id: fileA,
        url: signed,
        expires_at: "2026-12-08T10:05:00.000000Z",
      },
    });
    api.set(rowKey("recipes", rid(1)), { status: 200, body: first });
    api.set(updateKey("recipes", rid(1)), { status: 200, body: first });
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
    const sheet = page.getByRole("dialog");
    const photo = sheet.getByLabel(/^photo/);
    await expect(photo).toHaveValue(fileA);

    await photo.fill("0193f4c2-8a1e-7b3c-9d2f-5e6a7b8c9d0e");
    await sheet.getByRole("button", { name: "Save" }).click();
    await expect(page.locator("#row-field-photo-error")).toHaveText(
      "Use a file ID like fil_01jd8x3k9m2n4p5q6r7s8t9v0w.",
    );
    expect(api.sent(updateKey("recipes", rid(1)))).toHaveLength(0);

    await photo.fill(fileB);
    await sheet.getByRole("button", { name: "Save" }).click();
    await expect(sheet).toHaveCount(0);
    expect(lastBody(api, updateKey("recipes", rid(1)))).toEqual({
      photo: fileB,
    });
  });

  test("both delete dialogs say the photo file is deleted too", async ({
    page,
    api,
  }) => {
    answerPhotos(api);
    api.set(rowKey("recipes", rid(1)), {
      status: 200,
      body: recipe(1, { photo: { id: fileA, url: null, expires_at: null } }),
    });
    api.set(deleteKey("recipes", rid(1)), { status: 204 });
    await page.goto(rowsPath("recipes"));
    await hydrated(page);

    await page
      .getByRole("checkbox", { name: "Select all rows on this page" })
      .check();
    await page.getByRole("button", { name: "Delete", exact: true }).click();
    const many = page.getByRole("dialog", { name: "Delete 2 rows?" });
    await expect(many).toContainText(
      "The file in photo is deleted from its bucket too. This cannot be undone.",
    );
    await many.getByRole("button", { name: "Cancel" }).click();

    await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
    await page
      .getByRole("dialog")
      .getByRole("button", { name: "Delete row" })
      .click();
    await expect(
      page.getByRole("dialog", { name: "Delete this row?" }),
    ).toContainText("The file in photo is deleted from its bucket too.");
  });

  test("a table whose file columns keep their files adds no note", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await page
      .getByRole("checkbox", { name: "Select all rows on this page" })
      .check();
    await page.getByRole("button", { name: "Delete", exact: true }).click();
    const dialog = page.getByRole("dialog", { name: "Delete 2 rows?" });
    await expect(dialog).toContainText("This cannot be undone.");
    await expect(dialog).not.toContainText("deleted from");
  });
});

test.describe("file column forms (AC-17)", () => {
  test.beforeEach(({ api }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: postsSchema });
  });

  test("the Schema tab shows a file column's bucket and row delete action", async ({
    page,
  }) => {
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await expect(page.getByText("file in covers")).toBeVisible();
    await expect(page.getByText("row delete keeps the file")).toBeVisible();
  });

  test("Add column asks for the bucket from bucket.list and sends it with on_row_delete", async ({
    page,
    api,
  }) => {
    answerBuckets(api, ["avatars", "covers"]);
    answerPlan(
      api,
      sampleMigration({
        description: "Add column posts.avatar",
        operations: [
          {
            type: "add_column",
            table: "posts",
            column: "avatar",
            column_type: "file",
            required: false,
            default: null,
            unique: false,
            values: null,
            references: null,
            on_delete: null,
            bucket: "avatars",
            on_row_delete: "delete",
          },
        ],
      }),
    );
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add column" }).click();
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await dialog.getByLabel("Name").fill("avatar");
    await dialog.getByRole("combobox", { name: "Type" }).click();
    await page.getByRole("option", { name: "File" }).click();

    await dialog.getByRole("button", { name: "Review change" }).click();
    const bucket = dialog.getByRole("combobox", { name: "Bucket" });
    await expect(bucket).toHaveAttribute("aria-invalid", "true");
    await expect(
      dialog.getByText("Choose the bucket this column's files live in."),
    ).toBeVisible();
    expect(api.sent(plansKey)).toHaveLength(0);

    await bucket.click();
    await expect(page.getByRole("option")).toHaveText(["avatars", "covers"]);
    await page.getByRole("option", { name: "avatars" }).click();
    await dialog
      .getByRole("combobox", { name: "When a row is deleted" })
      .click();
    await page.getByRole("option", { name: "Delete the file too" }).click();
    await dialog.getByRole("button", { name: "Review change" }).click();

    await expect(review(page)).toBeVisible();
    expect(lastBody(api, plansKey)).toMatchObject({
      description: "Add column posts.avatar",
      operations: [
        {
          type: "add_column",
          table: "posts",
          column: "avatar",
          column_type: "file",
          bucket: "avatars",
          on_row_delete: "delete",
          references: null,
          on_delete: null,
        },
      ],
    });
    await expect(
      review(page).getByText(
        "Add column posts.avatar: file, optional, in bucket avatars, on row delete delete the file",
      ),
    ).toBeVisible();
  });

  test("a project with no buckets says to create one first", async ({
    page,
  }) => {
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add column" }).click();
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await dialog.getByRole("combobox", { name: "Type" }).click();
    await page.getByRole("option", { name: "File" }).click();
    await expect(
      dialog.getByText(
        "This project has no buckets yet. Create one in Storage first.",
      ),
    ).toBeVisible();
  });

  test("Edit changes the bucket and on_row_delete through alter_column", async ({
    page,
    api,
  }) => {
    answerBuckets(api, ["avatars", "covers"]);
    answerPlan(api);
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page
      .getByRole("button", { name: "Actions for column cover" })
      .click();
    await page.getByRole("menuitem", { name: "Edit" }).click();
    const dialog = page.getByRole("dialog", {
      name: "Edit column posts.cover",
    });
    const save = dialog.getByRole("button", { name: "Save" });
    await expect(save).toBeDisabled();
    await expect(dialog.getByRole("combobox", { name: "Bucket" })).toHaveText(
      "covers",
    );
    await dialog.getByRole("combobox", { name: "Bucket" }).click();
    await page.getByRole("option", { name: "avatars" }).click();
    await dialog
      .getByRole("combobox", { name: "When a row is deleted" })
      .click();
    await page.getByRole("option", { name: "Delete the file too" }).click();
    await save.click();
    await expect(review(page)).toBeVisible();
    expect(lastBody(api, plansKey)).toMatchObject({
      description: "Change column posts.cover",
      operations: [
        {
          type: "alter_column",
          table: "posts",
          column: "cover",
          bucket: "avatars",
          on_row_delete: "delete",
        },
      ],
    });
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds no WCAG A or AA violations on file cells in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    answerPhotos(api);
    await page.emulateMedia({ colorScheme });
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await expect(page.getByText(fileA)).toBeVisible();
    await noViolations(page);
  });

  test(`axe finds no WCAG A or AA violations on the add file column form in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: postsSchema });
    answerBuckets(api, ["avatars"]);
    await page.emulateMedia({ colorScheme });
    await page.goto(tablePath("schema", "posts"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add column" }).click();
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await dialog.getByRole("combobox", { name: "Type" }).click();
    await page.getByRole("option", { name: "File" }).click();
    await dialog.getByRole("button", { name: "Review change" }).click();
    await expect(
      dialog.getByRole("combobox", { name: "Bucket" }),
    ).toHaveAttribute("aria-invalid", "true");
    await noViolations(page);
  });

  test(`axe finds no WCAG A or AA violations on the delete note in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    answerPhotos(api);
    await page.emulateMedia({ colorScheme });
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await page
      .getByRole("checkbox", { name: "Select all rows on this page" })
      .check();
    await page.getByRole("button", { name: "Delete", exact: true }).click();
    await expect(
      page.getByRole("dialog", { name: "Delete 2 rows?" }),
    ).toContainText("deleted from its bucket too");
    await noViolations(page);
  });
}
