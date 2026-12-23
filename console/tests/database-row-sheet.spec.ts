import type { Page } from "@playwright/test";

import { expect, problem, signedIn, test } from "./fixtures";
import { lastBody } from "./database";
import { hydrated } from "./helpers";
import {
  answerRecipes,
  authorId,
  createKey,
  deleteKey,
  lastQuery,
  listKey,
  notFound,
  recipe,
  recipesSelect,
  rid,
  rowKey,
  rowsPage,
  rowsPath,
  updateKey,
} from "./rows";

const sheet = (page: Page) => page.getByRole("dialog");
const field = (page: Page, name: string) =>
  sheet(page).getByLabel(new RegExp(`^${name}`));

/** Opens the Rows tab of `recipes` with two rows and the first row's read answered. */
async function openRecipes(page: Page, api: import("./fixtures").ApiMock) {
  answerRecipes(api);
  api.set(rowKey("recipes", rid(1)), { status: 200, body: recipe(1) });
  await page.goto(rowsPath("recipes"));
  await hydrated(page);
}

test.describe("opening a row (spec 0037, AC-10)", () => {
  test("a click opens the sheet by address, focus goes to the first field and returns on close", async ({
    page,
    api,
  }) => {
    await openRecipes(page, api);
    const opener = page.getByRole("button", { name: `Open row ${rid(1)}` });
    await opener.click();
    await expect(page).toHaveURL(new RegExp(`row=${rid(1)}`));
    await expect(
      sheet(page).getByRole("heading", { name: "Row" }),
    ).toBeVisible();
    await expect(sheet(page)).toContainText(rid(1));
    await expect(sheet(page)).toContainText("A row of recipes.");
    expect(lastQuery(api, rowKey("recipes", rid(1))).get("select")).toBe(
      recipesSelect,
    );
    await expect(field(page, "title")).toBeFocused();
    await expect(field(page, "title")).toHaveValue("Recipe 1");
    await expect(field(page, "author_id")).toHaveText(/Ada/);
    await expect(
      sheet(page).getByRole("button", { name: "Save" }),
    ).toBeDisabled();

    await page.keyboard.press("Escape");
    await expect(sheet(page)).toHaveCount(0);
    await expect(page).not.toHaveURL(/row=/);
    await expect(opener).toBeFocused();
  });

  test("a deep link to a missing row says Row not found", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    api.set(rowKey("recipes", rid(7)), notFound("recipes"));
    await page.goto(rowsPath("recipes", `&row=${rid(7)}`));
    await hydrated(page);
    await expect(sheet(page).getByText("Row not found")).toBeVisible();
    await page.goto(rowsPath("recipes", "&row=not-a-uuid"));
    await hydrated(page);
    await expect(sheet(page).getByText("Row not found")).toBeVisible();
  });

  test("a viewer reads the row as a list and starts on Close", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await openRecipes(page, api);
    await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
    await expect(sheet(page).getByText("Recipe 1")).toBeVisible();
    await expect(sheet(page).getByText("Ada")).toBeVisible();
    await expect(sheet(page).getByRole("textbox")).toHaveCount(0);
    await expect(sheet(page).getByRole("button", { name: "Save" })).toHaveCount(
      0,
    );
    await expect(
      sheet(page).getByRole("button", { name: "Delete row" }),
    ).toHaveCount(0);
    await expect(
      sheet(page).getByRole("button", { name: "Close" }),
    ).toBeFocused();
  });
});

test.describe("insert and edit (AC-11, AC-12, AC-13)", () => {
  test("insert checks every field, sends only filled ones and says so", async ({
    page,
    api,
  }) => {
    await openRecipes(page, api);
    api.set(createKey("recipes"), { status: 201, body: recipe(3) });
    const insert = page.getByRole("button", { name: "Insert row" });
    await insert.click();
    await expect(
      sheet(page).getByRole("heading", { name: "Insert row" }),
    ).toBeVisible();
    await expect(sheet(page).getByText("Default: French")).toBeVisible();

    await field(page, "servings").fill("4.5");
    await sheet(page).getByRole("button", { name: "Insert" }).click();
    await expect(page.locator("#row-field-title-error")).toHaveText("Required");
    await expect(
      sheet(page).getByText("Use a whole number, like 42."),
    ).toBeVisible();
    await expect(field(page, "title")).toBeFocused();
    expect(api.sent(createKey("recipes"))).toHaveLength(0);

    await field(page, "title").fill("Leek soup");
    await field(page, "servings").fill("4");
    await field(page, "meta").fill('{"a": 1}');
    await sheet(page)
      .getByRole("button", { name: "Now, for cooked_at" })
      .click();
    await sheet(page).getByRole("button", { name: "Insert" }).click();
    await expect(sheet(page)).toHaveCount(0);
    const body = lastBody(api, createKey("recipes"));
    expect(Object.keys(body ?? {}).sort()).toEqual([
      "cooked_at",
      "meta",
      "servings",
      "title",
    ]);
    expect(body?.servings).toBe(4);
    expect(body?.meta).toEqual({ a: 1 });
    expect(lastQuery(api, createKey("recipes")).get("select")).toBe(
      recipesSelect,
    );
    await expect(page.getByText("Row inserted.")).toBeVisible();
    await expect(insert).toBeFocused();
  });

  test("save sends only changed fields, a cleared one as null", async ({
    page,
    api,
  }) => {
    await openRecipes(page, api);
    api.set(updateKey("recipes", rid(1)), { status: 200, body: recipe(1) });
    const opener = page.getByRole("button", { name: `Open row ${rid(1)}` });
    await opener.click();
    await field(page, "title").fill("Better soup");
    await field(page, "price").fill("");
    await sheet(page).getByRole("button", { name: "Save" }).click();
    await expect(sheet(page)).toHaveCount(0);
    expect(lastBody(api, updateKey("recipes", rid(1)))).toEqual({
      title: "Better soup",
      price: null,
    });
    await expect(page.getByText("Row saved.")).toBeVisible();
    await expect(opener).toBeFocused();
  });
});

test.describe("server answers in the sheet (AC-15)", () => {
  test("a field error, an unknown field and a unique violation", async ({
    page,
    api,
  }) => {
    await openRecipes(page, api);
    await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
    await field(page, "title").fill("Twice");
    api.set(
      updateKey("recipes", rid(1)),
      problem(400, "request.validation_failed", "1 field failed validation.", {
        errors: [
          { in: "body", field: "title", code: "too_long", detail: "Too long." },
          {
            in: "body",
            field: "zzz",
            code: "unknown",
            detail: "zzz is not a column.",
          },
        ],
      }),
      problem(
        409,
        "db.unique_violation",
        "A row of recipes already holds this value of title.",
      ),
    );
    await sheet(page).getByRole("button", { name: "Save" }).click();
    await expect(sheet(page).getByText("Too long.")).toBeVisible();
    await expect(sheet(page).getByRole("alert")).toContainText(
      "zzz is not a column.",
    );

    await sheet(page).getByRole("button", { name: "Save" }).click();
    await expect(sheet(page).getByRole("alert")).toContainText(
      "Another row already has this title.",
    );
    await expect(field(page, "title")).toHaveAttribute("aria-invalid", "true");
    await expect(field(page, "title")).toHaveValue("Twice");
  });

  test("a relation that does not exist and a row deleted meanwhile", async ({
    page,
    api,
  }) => {
    await openRecipes(page, api);
    await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
    await field(page, "title").fill("Other");
    api.set(
      updateKey("recipes", rid(1)),
      problem(409, "db.relation_not_found", "A related row does not exist.", {
        errors: [
          {
            in: "body",
            field: "author_id",
            code: "not_found",
            detail: "No row.",
          },
        ],
      }),
      notFound("recipes"),
    );
    await sheet(page).getByRole("button", { name: "Save" }).click();
    await expect(
      sheet(page).getByText("No row in authors has this ID."),
    ).toBeVisible();
    await sheet(page).getByRole("button", { name: "Save" }).click();
    await expect(
      sheet(page).getByText("This row no longer exists."),
    ).toBeVisible();
    await expect(sheet(page).getByRole("button", { name: "Save" })).toHaveCount(
      0,
    );
    await expect(
      sheet(page).getByRole("button", { name: "Delete row" }),
    ).toHaveCount(0);
  });
});

test.describe("the relation picker (AC-14)", () => {
  test("searches the display column, finds by ID, offers None and says when nothing matches", async ({
    page,
    api,
  }) => {
    await openRecipes(page, api);
    const authorsList = listKey("authors");
    api.set(
      authorsList,
      rowsPage([
        { id: authorId(1), name: "Ada" },
        { id: authorId(2), name: "Grace" },
      ]),
    );
    await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
    await field(page, "author_id").click();
    await expect(page.getByRole("option", { name: /Grace/ })).toBeVisible();
    await page.getByRole("combobox", { name: "Search authors" }).fill("gra");
    await expect
      .poll(() => lastQuery(api, authorsList).get("filter"))
      .toBe('name.contains."gra"');
    expect(lastQuery(api, authorsList).get("select")).toBe("id,name");
    expect(lastQuery(api, authorsList).get("sort")).toBe("name");
    expect(lastQuery(api, authorsList).get("limit")).toBe("10");
    await page.getByRole("option", { name: /Grace/ }).click();
    await expect(field(page, "author_id")).toHaveText(/Grace/);

    await field(page, "author_id").click();
    await page
      .getByRole("combobox", { name: "Search authors" })
      .fill(authorId(2));
    await expect
      .poll(() => lastQuery(api, authorsList).get("filter"))
      .toBe(`id.eq."${authorId(2)}"`);

    api.set(authorsList, rowsPage([]));
    await page.getByRole("combobox", { name: "Search authors" }).fill("zzz");
    await expect(page.getByText("No rows match")).toBeVisible();
    api.set(authorsList, problem(500, "internal.error", "Boom."));
    await page.getByRole("combobox", { name: "Search authors" }).fill("yyy");
    await expect(
      page.getByRole("alert").filter({ hasText: "Boom." }),
    ).toBeVisible();
    // Enter on Try again reads again; it never picks the highlighted "None".
    const reads = api.sent(authorsList).length;
    await page.getByRole("button", { name: "Try again" }).press("Enter");
    await expect
      .poll(() => api.sent(authorsList).length)
      .toBeGreaterThan(reads);
    await expect(field(page, "author_id")).toHaveText(/Grace/);
    await page.getByRole("option", { name: "None" }).click();
    await expect(field(page, "author_id")).toHaveText(/None/);
  });
});

test.describe("delete (AC-16)", () => {
  test("delete one row from the sheet", async ({ page, api }) => {
    await openRecipes(page, api);
    api.set(deleteKey("recipes", rid(1)), { status: 204 });
    await page.getByRole("button", { name: `Open row ${rid(1)}` }).click();
    await sheet(page).getByRole("button", { name: "Delete row" }).click();
    const confirm = page.getByRole("dialog", { name: "Delete this row?" });
    await expect(confirm).toContainText("This cannot be undone.");
    api.set(listKey("recipes"), rowsPage([recipe(2)]));
    await confirm.getByRole("button", { name: "Delete row" }).click();
    await expect(page.getByRole("dialog")).toHaveCount(0);
    expect(api.sent(deleteKey("recipes", rid(1)))).toHaveLength(1);
    await expect(page.getByText("Row deleted.")).toBeVisible();
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  });

  test("delete selected rows one at a time and report the failures", async ({
    page,
    api,
  }) => {
    answerRecipes(api, [recipe(1), recipe(2), recipe(3)]);
    api.set(deleteKey("recipes", rid(1)), { status: 204 });
    api.set(
      deleteKey("recipes", rid(2)),
      problem(
        409,
        "db.row_referenced",
        "Rows of orders still point at this row through recipe_id.",
      ),
    );
    api.set(
      deleteKey("recipes", rid(3)),
      problem(429, "rate_limited", "Slow down.", {}, { "Retry-After": "12" }),
    );
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await page
      .getByRole("checkbox", { name: "Select all rows on this page" })
      .check();
    await expect(page.getByText("3 selected")).toBeVisible();
    await page.getByRole("button", { name: "Delete", exact: true }).click();
    const confirm = page.getByRole("dialog", { name: "Delete 3 rows?" });
    await confirm.getByRole("button", { name: "Delete" }).click();
    await expect(confirm).toHaveCount(0);
    const order = api.requests
      .filter((r) => r.method === "DELETE")
      .map((r) => r.path.split("/").pop());
    expect(order).toEqual([rid(1), rid(2), rid(3)]);
    const alert = page
      .getByRole("alert")
      .filter({ hasText: "Deleted 1 of 3 rows." });
    await expect(alert).toContainText(
      "Rows of orders still point at this row through recipe_id.",
    );
    await expect(alert).toContainText(
      "Too many requests; try again in 12 seconds.",
    );
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
    await expect(page.getByText("3 selected")).toHaveCount(0);
  });
});
