import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { User } from "@orvano/management";

import {
  expect,
  page as pageOf,
  problem,
  sampleProject,
  sampleUser,
  test,
} from "./fixtures";
import { hydrated, projectId, projectPath } from "./helpers";

const users = projectPath("/project/auth/");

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

/** A second user: no email, blocked, an Apple account only. */
const appleUser: User = {
  ...sampleUser,
  id: "usr_01jf8k2m4q0000000000000002",
  email: null,
  email_verified: false,
  email_verified_at: null,
  has_password: false,
  labels: [],
  identities: [
    {
      id: "idn_01jf8k2m4q0000000000000002",
      provider: "apple",
      email: null,
      name: null,
      created_at: "2026-12-03T09:00:00.000000Z",
      last_sign_in_at: "2026-12-03T09:00:00.000000Z",
    },
  ],
  blocked: true,
  blocked_at: "2026-12-06T09:00:00.000000Z",
  last_sign_in_at: null,
  password_changed_at: null,
};

function lastSearch(
  api: { sent: (key: string) => { search: string }[] },
  key = "GET /v1/auth/users",
) {
  const sent = api.sent(key);
  return new URLSearchParams(sent[sent.length - 1]?.search ?? "");
}

test.describe("auth, users (spec 0027, AC-17)", () => {
  test("Users is the Auth landing tab and lists each user's methods, labels and status", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/auth/users", {
      status: 200,
      body: pageOf([sampleUser, appleUser]),
    });
    await page.goto(users);
    await hydrated(page);
    await expect(page).toHaveTitle("Auth users · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("Auth");

    const tabs = page.getByRole("navigation", { name: "Auth pages" });
    await expect(tabs.getByRole("link")).toHaveText([
      "Users",
      "Sign in methods",
      "Emails",
      "Security",
    ]);
    await expect(tabs.getByRole("link", { name: "Users" })).toHaveAttribute(
      "aria-current",
      "page",
    );

    const rows = page.getByRole("table").getByRole("row");
    await expect(rows).toHaveCount(3);
    const grace = rows.nth(1);
    await expect(grace).toContainText(sampleUser.email!);
    await expect(grace).toContainText(sampleUser.id);
    await expect(grace).toContainText("Password");
    await expect(grace).toContainText("Magic link, passcode");
    await expect(grace).toContainText("Google");
    await expect(grace).toContainText("pro");
    await expect(grace).toContainText("Active");
    await expect(grace).toContainText("Dec 2, 2026");
    const apple = rows.nth(2);
    await expect(apple).toContainText("No email");
    await expect(apple).toContainText("Apple");
    await expect(apple).not.toContainText("Password");
    await expect(apple).toContainText("Blocked");
    await expect(apple).toContainText("Never");

    const sent = api.sent("GET /v1/auth/users");
    expect(sent[0]!.headers["orvano-project"]).toBe(sampleProject.id);
    expect(sent[0]!.search).toBe("?limit=25");
  });

  test("a row opens the user page under Auth", async ({ page, api }) => {
    api.set("GET /v1/auth/users", {
      status: 200,
      body: pageOf([sampleUser]),
    });
    await page.goto(users);
    await hydrated(page);
    await page.getByRole("link", { name: sampleUser.email! }).click();
    await expect(page).toHaveURL(
      new RegExp(
        `/console/project/auth/user/\\?project=${projectId}&user=${sampleUser.id}$`,
      ),
    );
    await expect(page).toHaveTitle("Auth user · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      sampleUser.email!,
    );
    await expect(
      page
        .getByRole("navigation", { name: "Project" })
        .getByRole("link", { name: "Auth" }),
    ).toHaveAttribute("aria-current", "page");

    // A click elsewhere on a row opens it too.
    await page.getByRole("link", { name: "Users", exact: true }).click();
    await expect(page).toHaveTitle("Auth users · Orvano");
    await page.getByRole("cell", { name: "Active" }).click();
    await expect(page).toHaveTitle("Auth user · Orvano");
  });

  test("search, label and status live in the address and the request", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/auth/users", {
      status: 200,
      body: pageOf([sampleUser]),
    });
    await page.goto(users);
    await hydrated(page);
    const filters = page.getByRole("search", { name: "Filter users" });

    await filters.getByLabel("Search").fill(" grace% ");
    await filters.getByLabel("Search").press("Enter");
    await expect(page).toHaveURL(/[?&]q=grace%25(&|$)/);
    await expect.poll(() => lastSearch(api).get("search")).toBe("grace%");

    await filters.getByLabel("Label").fill("pro");
    await filters.getByLabel("Label").press("Enter");
    await expect(page).toHaveURL(/[?&]label=pro(&|$)/);
    await expect.poll(() => lastSearch(api).get("label")).toBe("pro");

    await filters.getByLabel("Status").click();
    await page.getByRole("option", { name: "Blocked" }).click();
    await expect(page).toHaveURL(/[?&]status=blocked(&|$)/);
    await expect.poll(() => lastSearch(api).get("blocked")).toBe("true");

    await filters.getByLabel("Status").click();
    await page.getByRole("option", { name: "Active" }).click();
    await expect(page).toHaveURL(/[?&]status=active(&|$)/);
    await expect.poll(() => lastSearch(api).get("blocked")).toBe("false");
    expect(lastSearch(api).get("search")).toBe("grace%");
    expect(lastSearch(api).get("label")).toBe("pro");

    await filters.getByLabel("Status").click();
    await page.getByRole("option", { name: "All users" }).click();
    await expect(page).not.toHaveURL(/status=/);
    await expect.poll(() => lastSearch(api).has("blocked")).toBe(false);

    // A reload keeps the filters in their fields.
    await page.reload();
    await hydrated(page);
    await expect(filters.getByLabel("Search")).toHaveValue("grace%");
    await expect(filters.getByLabel("Label")).toHaveValue("pro");

    // A label that breaks the format shows its rule and sends nothing.
    const before = api.sent("GET /v1/auth/users").length;
    await filters.getByLabel("Label").fill("Pro");
    await filters.getByLabel("Label").press("Enter");
    await expect(
      filters.getByText(
        "Use 1 to 36 lowercase letters, digits, _ or -, starting with a letter or digit.",
      ),
    ).toBeVisible();
    await expect(
      page.getByText("Fix the highlighted filter to see users."),
    ).toBeVisible();
    expect(api.sent("GET /v1/auth/users")).toHaveLength(before);
  });

  test("Load more asks for the next page and adds it", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/auth/users",
      { status: 200, body: pageOf([sampleUser], "next-page") },
      { status: 200, body: pageOf([appleUser]) },
    );
    await page.goto(users);
    await hydrated(page);
    const rows = page.getByRole("table").getByRole("row");
    await expect(rows).toHaveCount(2);
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(rows).toHaveCount(3);
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    expect(lastSearch(api).get("cursor")).toBe("next-page");
  });

  test("with no users, it says so; with no match, Clear filters empties the address", async ({
    page,
  }) => {
    await page.goto(users);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "No users yet." }),
    ).toBeVisible();

    await page.goto(`${users}&q=nobody&status=blocked`);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "No users match these filters." }),
    ).toBeVisible();
    await page
      .getByRole("main")
      .getByRole("button", { name: "Clear filters" })
      .last()
      .click();
    await expect(page).toHaveURL(
      new RegExp(`/console/project/auth/\\?project=${projectId}$`),
    );
    await expect(
      page.getByRole("heading", { name: "No users yet." }),
    ).toBeVisible();
    await expect(page.getByRole("search").getByLabel("Search")).toHaveValue("");
  });

  test("a failed load shows the problem and Try again loads it", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/auth/users",
      problem(500, "internal", "Something broke."),
      { status: 200, body: pageOf([sampleUser]) },
    );
    await page.goto(users);
    await hydrated(page);
    await expect(page.getByRole("main").getByRole("alert")).toContainText(
      "Something broke.",
    );
    await page.getByRole("button", { name: "Try again" }).click();
    await expect(
      page.getByRole("link", { name: sampleUser.email! }),
    ).toBeVisible();
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`passes axe in ${colorScheme}`, async ({ page, api }) => {
      api.set("GET /v1/auth/users", {
        status: 200,
        body: pageOf([sampleUser, appleUser], "more"),
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(users);
      await hydrated(page);
      await expect(page.getByRole("table")).toBeVisible();
      await axe(page);
    });
  }
});
