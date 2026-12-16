import type { Schema } from "@orvano/management";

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

test.describe("the Permissions tab (spec 0034, AC-8)", () => {
  test("shows each action as a fieldset with the saved rules ticked", async ({
    page,
  }) => {
    await page.goto(tablePath("permissions", "posts"));
    await hydrated(page);
    const read = page.getByRole("group", { name: "Read" });
    await expect(read.getByRole("checkbox", { name: "Anyone" })).toBeChecked();
    await expect(
      read.getByRole("checkbox", { name: "Signed in users" }),
    ).not.toBeChecked();
    await expect(
      page
        .getByRole("group", { name: "Update" })
        .getByRole("checkbox", { name: "The row's owner" }),
    ).toBeChecked();
    await expect(
      page.getByText(
        "Server keys, project members and agent tokens with the admin scope skip these rules.",
      ),
    ).toBeVisible();
    await expect(page.getByText(/as open as your sign up is/)).toBeVisible();
    await expect(
      page.getByText("No app user or visitor can reach this table yet."),
    ).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  test("a table with no rules shows the callout", async ({ page }) => {
    await page.goto(tablePath("permissions", "authors"));
    await hydrated(page);
    await expect(
      page.getByText("No app user or visitor can reach this table yet."),
    ).toBeVisible();
  });

  test("Save plans one set_rules with only the changed actions; the review shows the exposes warning", async ({
    page,
    api,
  }) => {
    answerPlan(
      api,
      sampleMigration({
        description: "Set rules on posts",
        operations: [
          {
            type: "set_rules",
            table: "posts",
            rules: { read: ["any", "users"], delete: ["owner", "label:admin"] },
          },
        ],
        warnings: [
          {
            operation: 0,
            kind: "exposes",
            target: "posts",
            message: "Anyone can read every row of posts.",
          },
        ],
      }),
    );
    await page.goto(tablePath("permissions", "posts"));
    await hydrated(page);
    await page
      .getByRole("group", { name: "Read" })
      .getByRole("checkbox", { name: "Signed in users" })
      .click();

    const remove = page.getByRole("group", { name: "Delete" });
    const label = remove.getByLabel("Add a label to Delete");
    await label.fill("Admin");
    await remove.getByRole("button", { name: "Add label to Delete" }).click();
    await expect(label).toHaveAttribute("aria-invalid", "true");
    await label.fill("admin");
    await remove.getByRole("button", { name: "Add label to Delete" }).click();
    await expect(remove.getByText("admin", { exact: true })).toBeVisible();
    await label.fill("admin");
    await label.press("Enter");
    await expect(remove.getByText("Already in the list.")).toBeVisible();

    const user = remove.getByLabel("Add a user to Delete");
    await user.fill("usr_nope");
    await user.press("Enter");
    await expect(user).toHaveAttribute("aria-invalid", "true");

    await expect(page.getByText("2 actions changed")).toBeVisible();
    await page.getByRole("button", { name: "Save" }).click();
    await expect(review(page)).toBeVisible();
    expect(lastBody(api, plansKey)).toEqual({
      description: "Set rules on posts",
      operations: [
        {
          type: "set_rules",
          table: "posts",
          rules: { read: ["any", "users"], delete: ["owner", "label:admin"] },
        },
      ],
    });
    await expect(
      review(page).getByText("Exposes", { exact: true }),
    ).toBeVisible();
    await expect(
      review(page).getByText(
        "Set rules on posts: read anyone, signed in users; delete the row's owner, label:admin",
      ),
    ).toBeVisible();
  });

  test("update with nobody on read is refused before sending", async ({
    page,
    api,
  }) => {
    await page.goto(tablePath("permissions", "authors"));
    await hydrated(page);
    const update = page.getByRole("group", { name: "Update" });
    await update.getByRole("checkbox", { name: "The row's owner" }).click();
    await page.getByRole("button", { name: "Save" }).click();
    await expect(update.getByText(/Add someone to Read first/)).toBeVisible();
    expect(api.sent(plansKey)).toHaveLength(0);
  });

  test("Reset restores the saved rules; unticking and ticking again is no change", async ({
    page,
  }) => {
    await page.goto(tablePath("permissions", "posts"));
    await hydrated(page);
    const anyone = page
      .getByRole("group", { name: "Read" })
      .getByRole("checkbox", { name: "Anyone" });
    const save = page.getByRole("button", { name: "Save" });
    await anyone.click();
    await expect(save).toBeEnabled();
    await anyone.click();
    await expect(save).toBeDisabled();
    await anyone.click();
    await page.getByRole("button", { name: "Reset" }).click();
    await expect(anyone).toBeChecked();
    await expect(save).toBeDisabled();
  });

  test("a refetch under unsaved changes keeps them and says the saved rules moved", async ({
    page,
    api,
  }) => {
    await page.goto(tablePath("permissions", "posts"));
    await hydrated(page);
    await page
      .getByRole("group", { name: "Create" })
      .getByRole("checkbox", { name: "Anyone" })
      .click();
    const moved: Schema = {
      ...sampleSchema,
      version: 5,
      tables: sampleSchema.tables.map((t) =>
        t.name === "posts"
          ? { ...t, rules: { ...t.rules, update: ["owner", "users"] } }
          : t,
      ),
    };
    api.set("GET /v1/db/default/schema", { status: 200, body: moved });
    // Coming back to the tab refetches the schema (TanStack Query's focus refetch).
    await page.evaluate(() =>
      window.dispatchEvent(new Event("visibilitychange")),
    );
    await expect(
      page.getByText(/The saved rules changed elsewhere/),
    ).toBeVisible();
    await expect(
      page
        .getByRole("group", { name: "Create" })
        .getByRole("checkbox", { name: "Anyone" }),
    ).toBeChecked();
  });

  test("a viewer sees the rules disabled with no Save or Reset", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.goto(tablePath("permissions", "posts"));
    await hydrated(page);
    await expect(
      page
        .getByRole("group", { name: "Read" })
        .getByRole("checkbox", { name: "Anyone" }),
    ).toBeDisabled();
    await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Reset" })).toHaveCount(0);
    await expect(page.getByLabel("Add a label to Read")).toHaveCount(0);
  });
});
