import { answerPlan, review } from "./database";
import { expect, problem, sampleMigration, signedIn, test } from "./fixtures";
import { hydrated, projectPath } from "./helpers";
import {
  answerRecipes,
  countKey,
  lastQuery,
  listKey,
  recipe,
  recipesSelect,
  rid,
  row,
  rowsPage,
  rowsPath,
  rowsSchema,
  statsKey,
} from "./rows";

const grid = (page: import("@playwright/test").Page) =>
  page.getByRole("table", { name: "Rows of recipes" });

/** The range above the grid (the paging status region repeats it for screen readers). */
const range = (page: import("@playwright/test").Page, text: string) =>
  page.getByRole("paragraph").filter({ hasText: new RegExp(`^${text}$`) });

test.describe("navigation and estimates (spec 0037, AC-1, AC-2)", () => {
  test("the panel shows estimates and its links open the Rows tab, first and current", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    const panel = page.getByRole("navigation", { name: "Tables" });
    const authors = panel.getByRole("link", { name: /^authors/ });
    await expect(authors).toContainText("8,931");
    await expect(authors).toContainText("about 8,931 rows");
    await expect(panel.getByRole("link", { name: /^recipes/ })).toContainText(
      "12K",
    );
    await expect(panel.getByText("Row counts are estimates.")).toBeVisible();

    // The landing's Rows column.
    const landingRows = page
      .getByRole("region", { name: "Tables" })
      .getByRole("row");
    await expect(landingRows.nth(2).getByRole("cell").nth(1)).toContainText(
      "12K",
    );

    await panel.getByRole("link", { name: /^recipes/ }).click();
    await expect(page).toHaveURL(/\/database\/\?project=.*&table=recipes$/);
    await expect(page).toHaveTitle("Database · Orvano");
    const tabs = page.getByRole("navigation", { name: "Table pages" });
    await expect(tabs.getByRole("link").first()).toHaveText("Rows");
    await expect(tabs.getByRole("link", { name: "Rows" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    await expect(grid(page)).toBeVisible();
    await expect(
      page.getByRole("button", { name: "Insert row" }),
    ).toBeVisible();
    await expect(
      page.getByRole("button", { name: "Add column" }),
    ).toBeVisible();
  });

  test("a failed stats read shows no counts and nothing else changes", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    api.set(statsKey, problem(500, "internal.error", "Boom."));
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    const panel = page.getByRole("navigation", { name: "Tables" });
    await expect(panel.getByRole("link", { name: "authors" })).toHaveText(
      "authors",
    );
    await expect(panel.getByText("Row counts are estimates.")).toHaveCount(0);
  });

  test("renaming from the Rows tab stays on Rows under the new name", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    const plan = sampleMigration({
      description: "Rename table recipes to dishes",
      operations: [
        { type: "rename_table", table: "recipes", new_name: "dishes" },
      ],
    });
    answerPlan(api, plan);
    api.set(listKey("dishes"), rowsPage([recipe(1)]));
    api.set(countKey("dishes"), { status: 200, body: { count: 1 } });
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await page.getByRole("button", { name: "Table actions" }).click();
    await page.getByRole("menuitem", { name: "Rename table" }).click();
    const dialog = page.getByRole("dialog", { name: "Rename recipes" });
    await dialog.getByLabel("New name").fill("dishes");
    await dialog.getByRole("button", { name: "Review change" }).click();
    api.set("GET /v1/db/default/schema", {
      status: 200,
      body: {
        ...rowsSchema,
        version: 8,
        tables: rowsSchema.tables.map((t) =>
          t.name === "recipes" ? { ...t, name: "dishes" } : t,
        ),
      },
    });
    await review(page).getByRole("button", { name: "Apply" }).click();
    await expect(page).toHaveURL(/\/database\/\?project=.*table=dishes$/);
    await expect(
      page.getByRole("table", { name: "Rows of dishes" }),
    ).toBeVisible();
  });

  test("an unknown table shows Table not found", async ({ page, api }) => {
    answerRecipes(api);
    await page.goto(rowsPath("nope"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Table not found" }),
    ).toBeVisible();
  });
});

test.describe("the grid (AC-4, AC-5, AC-6)", () => {
  test("columns in order with types, cells by type, and the select sent", async ({
    page,
    api,
  }) => {
    answerRecipes(api, [
      recipe(1),
      recipe(2, {
        title: "",
        servings: null,
        vegan: false,
        author_id: rid(99),
        ref_author_id: null,
      }),
    ]);
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    const headers = grid(page).getByRole("columnheader");
    // The checkbox column, then id, the user columns, owner_id, created_at and updated_at.
    await expect(headers).toHaveText([
      "",
      "id uuid",
      "title text",
      "servings integer",
      "price decimal",
      "vegan boolean",
      "cooked_at datetime",
      "meta json",
      "cuisine enum",
      "author_id → authors",
      "photo file",
      "owner_id uuid",
      "created_at datetime",
      "updated_at datetime",
    ]);
    expect(lastQuery(api, listKey("recipes")).get("select")).toBe(
      recipesSelect,
    );
    expect(lastQuery(api, listKey("recipes")).get("limit")).toBe("50");

    const first = grid(page).getByRole("row").nth(1);
    await expect(
      first.getByRole("button", { name: `Open row ${rid(1)}` }),
    ).toBeVisible();
    await expect(first).toContainText("Recipe 1");
    await expect(first).toContainText("12.50");
    await expect(first).toContainText("true");
    await expect(first).toContainText('{"spicy":false}');
    await expect(first).toContainText("Thai");
    await expect(first).toContainText("Ada");
    await expect(first.locator(`[title="${authorIdOf()}"]`)).toHaveText("Ada");
    await expect(first.locator("time").first()).toHaveAttribute(
      "datetime",
      "2026-12-01T18:00:00.000Z",
    );

    const second = grid(page).getByRole("row").nth(2);
    await expect(second).toContainText('""');
    await expect(second).toContainText("NULL");
    await expect(second).toContainText("false");
    await expect(second).toContainText(rid(99));
    await expect(range(page, "1–2 of 2 rows")).toBeVisible();
  });

  test("more than 10 relations expand only the first 10, with keys that never collide", async ({
    page,
    api,
  }) => {
    const relations = Array.from({ length: 12 }, (_, i) => ({
      name: `a${i}_id`,
      type: "relation",
      required: false,
      default: null,
      values: null,
      references: "authors",
      on_delete: "set_null",
      system: false,
    }));
    const wide = {
      ...rowsSchema,
      tables: [
        rowsSchema.tables[0],
        {
          ...rowsSchema.tables[1],
          name: "wide",
          columns: [
            ...rowsSchema.tables[1].columns.filter((c) => c.system),
            {
              ...relations[0],
              name: "ref_a0_id",
              type: "text",
              references: null,
            },
            ...relations,
          ],
        },
      ],
    };
    answerRecipes(api);
    api.set("GET /v1/db/default/schema", { status: 200, body: wide });
    api.set(listKey("wide"), rowsPage([row(1)]));
    api.set(countKey("wide"), { status: 200, body: { count: 1 } });
    await page.goto(rowsPath("wide"));
    await hydrated(page);
    await expect(grid(page).or(page.getByRole("table"))).toBeVisible();
    const select = lastQuery(api, listKey("wide")).get("select") ?? "";
    // Commas inside an expansion's field list do not split it.
    const parts = select.split(/,(?![^(]*\))/);
    expect(parts[0]).toBe("*");
    expect(parts.length).toBe(11);
    expect(parts[1]).toBe("ref_a0_id_2:a0_id(id,name)");
    expect(parts[10]).toBe("ref_a9_id:a9_id(id,name)");
  });
});

function authorIdOf() {
  return "0193f4c2-0000-7000-8000-000000000001";
}

test.describe("paging (AC-7)", () => {
  test("Next and Previous walk the cursors, the range follows and the size resets", async ({
    page,
    api,
  }) => {
    answerRecipes(api, [], 120);
    api.set(listKey("recipes"), rowsPage([recipe(1), recipe(2)], "c2"));
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await expect(range(page, "1–2 of 120 rows")).toBeVisible();

    const previous = page.getByRole("button", { name: "Previous" });
    const next = page.getByRole("button", { name: "Next" });
    await expect(previous).toHaveAttribute("aria-disabled", "true");

    api.set(listKey("recipes"), rowsPage([recipe(3)], null));
    await next.click();
    await expect(range(page, "51–51 of 120 rows")).toBeVisible();
    expect(lastQuery(api, listKey("recipes")).get("cursor")).toBe("c2");
    await expect(next).toHaveAttribute("aria-disabled", "true");
    await expect(next).toBeFocused();
    await expect(
      page.getByRole("status").filter({ hasText: "51–51" }),
    ).toHaveCount(1);

    api.set(listKey("recipes"), rowsPage([recipe(1), recipe(2)], "c2"));
    await previous.click();
    await expect(range(page, "1–2 of 120 rows")).toBeVisible();
    expect(lastQuery(api, listKey("recipes")).get("cursor")).toBeNull();

    await page.getByRole("combobox", { name: "Rows per page" }).click();
    await page.getByRole("option", { name: "25" }).click();
    await expect
      .poll(() => lastQuery(api, listKey("recipes")).get("limit"))
      .toBe("25");
  });

  test("the range shows without a total when the count fails", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    api.set(countKey("recipes"), problem(500, "internal.error", "Boom."));
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await expect(range(page, "Rows 1–2")).toBeVisible();
  });

  test("a stale cursor goes back to the first page with a notice", async ({
    page,
    api,
  }) => {
    answerRecipes(api, [], 3);
    api.set(listKey("recipes"), rowsPage([recipe(1)], "c2"));
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    api.set(
      listKey("recipes"),
      problem(400, "pagination.cursor_invalid", "The cursor is stale."),
      rowsPage([recipe(1)], "c2"),
    );
    await page.getByRole("button", { name: "Next" }).click();
    await expect(
      page.getByText(
        "The rows changed, so the grid went back to the first page.",
      ),
    ).toBeVisible();
    await expect(range(page, "1–1 of 3 rows")).toBeVisible();
  });
});

test.describe("filters (AC-8)", () => {
  test("a filter is quoted and escaped, shown as a chip, kept in the address and removed", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await page.getByRole("button", { name: "Filter", exact: true }).click();
    await page.getByRole("combobox", { name: "Column" }).click();
    await page.getByRole("option", { name: "title" }).click();
    await page.getByRole("combobox", { name: "Operator" }).click();
    await page.getByRole("option", { name: "contains" }).click();
    await page.getByRole("textbox", { name: "Value" }).fill('a,"b\\');
    await page.getByRole("button", { name: "Add filter" }).click();

    const sent = 'title.contains."a,\\"b\\\\"';
    await expect
      .poll(() => lastQuery(api, listKey("recipes")).get("filter"))
      .toBe(sent);
    expect(lastQuery(api, countKey("recipes")).get("filter")).toBe(sent);
    expect(new URL(page.url()).searchParams.get("filter")).toBe(sent);
    const chip = page.getByRole("button", {
      name: 'Remove filter title contains a,"b\\',
    });
    await expect(chip).toBeVisible();

    await page.reload();
    await hydrated(page);
    await expect(chip).toBeVisible();
    await chip.click();
    await expect
      .poll(() => new URL(page.url()).searchParams.get("filter"))
      .toBeNull();
  });

  test("is one of and is empty build the API's list and bare is_null", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await page.getByRole("button", { name: "Filter", exact: true }).click();
    await page.getByRole("combobox", { name: "Column" }).click();
    await page.getByRole("option", { name: "cuisine" }).click();
    await page.getByRole("combobox", { name: "Operator" }).click();
    await page.getByRole("option", { name: "is one of" }).click();
    await page.getByRole("checkbox", { name: "French" }).check();
    await page.getByRole("checkbox", { name: "Thai" }).check();
    await page.getByRole("button", { name: "Add filter" }).click();
    await expect(
      page.getByText("cuisine is one of French, Thai"),
    ).toBeVisible();

    await page.getByRole("button", { name: "Filter", exact: true }).click();
    await page.getByRole("combobox", { name: "Column" }).click();
    await page.getByRole("option", { name: "author_id" }).click();
    await page.getByRole("combobox", { name: "Operator" }).click();
    await page.getByRole("option", { name: "is empty", exact: true }).click();
    await page.getByRole("button", { name: "Add filter" }).click();
    await expect
      .poll(() => lastQuery(api, listKey("recipes")).get("filter"))
      .toBe('cuisine.in.("French","Thai"),author_id.is_null.true');
    await expect(page.getByText("author_id is empty")).toBeVisible();

    await page.getByRole("button", { name: "Clear filters" }).click();
    await expect
      .poll(() => new URL(page.url()).searchParams.get("filter"))
      .toBeNull();
  });

  test("a bare value from a link shows as a chip; a bad filter is cleared with a notice", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    await page.goto(rowsPath("recipes", "&filter=vegan.eq.true"));
    await hydrated(page);
    await expect(page.getByText("vegan is true")).toBeVisible();
    expect(lastQuery(api, listKey("recipes")).get("filter")).toBe(
      "vegan.eq.true",
    );

    await page.goto(rowsPath("recipes", "&filter=title.zz.1"));
    await hydrated(page);
    await expect(
      page.getByText(
        "The filter in the address could not be read and was cleared.",
      ),
    ).toBeVisible();
    expect(new URL(page.url()).searchParams.get("filter")).toBeNull();
  });

  test("a filter that matches nothing shows No rows match", async ({
    page,
    api,
  }) => {
    answerRecipes(api, []);
    await page.goto(rowsPath("recipes", "&filter=vegan.eq.true"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "No rows match" }),
    ).toBeVisible();
  });
});

test.describe("sort (AC-9)", () => {
  test("a column and direction sort the grid, marked with aria-sort", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await page.getByRole("button", { name: "Sort: none" }).click();
    await page.getByRole("combobox", { name: "Column" }).click();
    await page.getByRole("option", { name: "servings" }).click();
    await page.getByRole("combobox", { name: "Direction" }).click();
    await page.getByRole("option", { name: "Descending" }).click();
    await expect
      .poll(() => lastQuery(api, listKey("recipes")).get("sort"))
      .toBe("-servings");
    await page.keyboard.press("Escape");
    await expect(
      page.getByRole("button", { name: "Sort: servings ↓" }),
    ).toBeVisible();
    await expect(
      grid(page).getByRole("columnheader", { name: /^servings/ }),
    ).toHaveAttribute("aria-sort", "descending");
  });

  test("a three key sort from the address is sent and listed", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    await page.goto(rowsPath("recipes", "&sort=cuisine,-created_at,title"));
    await hydrated(page);
    await expect(
      page.getByRole("button", {
        name: "Sort: cuisine ↑, created_at ↓, title ↑",
      }),
    ).toBeVisible();
    expect(lastQuery(api, listKey("recipes")).get("sort")).toBe(
      "cuisine,-created_at,title",
    );
  });
});

test.describe("states and roles (AC-17, AC-18)", () => {
  test("an empty table offers Insert row; a bad filter offers to clear", async ({
    page,
    api,
  }) => {
    answerRecipes(api, []);
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "No rows yet" }),
    ).toBeVisible();

    api.set(
      listKey("recipes"),
      problem(404, "db.column_not_found", "recipes has no column nope."),
    );
    await page.goto(rowsPath("recipes", "&filter=nope.eq.1"));
    await hydrated(page);
    await expect(
      page.getByText("The filter or sort could not be used"),
    ).toBeVisible();
    api.set(listKey("recipes"), rowsPage([recipe(1)]));
    await page.getByRole("button", { name: "Clear filters and sort" }).click();
    await expect(grid(page)).toBeVisible();
  });

  test("a timeout says how to narrow the query", async ({ page, api }) => {
    answerRecipes(api);
    api.set(
      listKey("recipes"),
      problem(503, "db.query_timeout", "The query took too long.", {
        hint: "Narrow the filter or add an index.",
      }),
    );
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await expect(
      page.getByText("Narrow the filter or add an index."),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "Try again" })).toBeVisible();
  });

  test("a viewer browses with no change controls and both notes", async ({
    page,
    api,
  }) => {
    answerRecipes(api);
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.goto(rowsPath("recipes"));
    await hydrated(page);
    await expect(grid(page)).toBeVisible();
    await expect(
      page.getByText(
        "You have read access. Developers and admins change rows and the schema.",
      ),
    ).toBeVisible();
    await expect(page.getByText(/You see every row\./)).toBeVisible();
    await expect(
      page.getByRole("link", { name: "the Permissions tab" }),
    ).toBeVisible();
    for (const name of ["Insert row", "Add column", "Table actions"]) {
      await expect(page.getByRole("button", { name })).toHaveCount(0);
    }
    await expect(grid(page).getByRole("checkbox")).toHaveCount(0);
  });
});
