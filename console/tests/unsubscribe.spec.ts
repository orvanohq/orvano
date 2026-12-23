import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";

import { expect, problem, signedIn, test } from "./fixtures";
import { hydrated, path, tabKey } from "./helpers";

const token = "A".repeat(107);
const linkPath = `${path("/unsubscribe/")}#token=${token}`;

const subscribed = {
  project_name: "recipes-prod",
  topic_name: "Product news",
  subscribed: true,
};

const invalid = problem(
  404,
  "email.unsubscribe_link_invalid",
  "This unsubscribe link does not work.",
);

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

test.describe("unsubscribe page (spec 0054, AC-20)", () => {
  test.beforeEach(({ api }) => {
    api.signedOut();
  });

  test("names the project and topic, unsubscribes by keyboard, and says so", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/unsubscribe", { status: 200, body: subscribed });
    api.set("POST /v1/email/unsubscribe", {
      status: 200,
      body: { ...subscribed, subscribed: false },
    });
    await page.goto(linkPath);
    await hydrated(page);
    await expect(page).toHaveTitle("Unsubscribe · Orvano");
    // Signed out, and never sent to sign in.
    await expect(page).toHaveURL(/\/console\/unsubscribe\/#token=/);
    await expect(
      page.getByRole("heading", {
        level: 1,
        name: "Unsubscribe from Product news?",
      }),
    ).toBeVisible();
    await expect(page.getByText("from recipes-prod")).toBeVisible();
    const get = api.sent("GET /v1/email/unsubscribe")[0]!;
    expect(new URLSearchParams(get.search).get("token")).toBe(token);
    expect(api.sent("POST /v1/email/unsubscribe")).toHaveLength(0);

    // Keyboard only: tab to the button and press Enter.
    const button = page.getByRole("button", { name: "Unsubscribe" });
    for (
      let i = 0;
      i < 10 && !(await button.evaluate((b) => b === document.activeElement));
      i++
    ) {
      await page.keyboard.press(tabKey());
    }
    await expect(button).toBeFocused();
    await page.keyboard.press("Enter");

    const done = page.getByRole("heading", {
      level: 1,
      name: "You're unsubscribed from Product news.",
    });
    await expect(done).toBeVisible();
    await expect(done).toBeFocused();
    await expect(
      page.getByText(
        "recipes-prod won't send you Product news email any more.",
      ),
    ).toBeVisible();
    const post = api.sent("POST /v1/email/unsubscribe")[0]!;
    expect(new URLSearchParams(post.search).get("token")).toBe(token);
  });

  test("says so when the user is already unsubscribed", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/unsubscribe", {
      status: 200,
      body: { ...subscribed, subscribed: false },
    });
    await page.goto(linkPath);
    await expect(
      page.getByRole("heading", {
        level: 1,
        name: "You're not subscribed to Product news.",
      }),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "Unsubscribe" })).toHaveCount(
      0,
    );
  });

  test("a link that does not verify says it no longer works", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/unsubscribe", invalid);
    await page.goto(linkPath);
    await expect(
      page.getByRole("heading", {
        level: 1,
        name: "This unsubscribe link no longer works.",
      }),
    ).toBeVisible();
    await expect(
      page.getByText("You won't get more email from it."),
    ).toBeVisible();
  });

  test("a server that cannot answer never says the link is dead, and Try again reads it", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/email/unsubscribe",
      problem(500, "server.error", "Something broke."),
      { status: 200, body: subscribed },
    );
    await page.goto(linkPath);
    await expect(
      page.getByRole("alert").filter({ hasText: "Something broke." }),
    ).toBeVisible();
    await expect(
      page.getByText("You won't get more email from it."),
    ).toHaveCount(0);
    await page.getByRole("button", { name: "Try again" }).click();
    await expect(
      page.getByRole("button", { name: "Unsubscribe" }),
    ).toBeVisible();
  });

  test("a link with no token says it no longer works and asks nothing", async ({
    page,
    api,
  }) => {
    await page.goto(path("/unsubscribe/"));
    await expect(
      page.getByRole("heading", {
        level: 1,
        name: "This unsubscribe link no longer works.",
      }),
    ).toBeVisible();
    expect(api.sent("GET /v1/email/unsubscribe")).toHaveLength(0);
  });

  test("a link that stopped working between the read and the click says so", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/unsubscribe", { status: 200, body: subscribed });
    api.set("POST /v1/email/unsubscribe", invalid);
    await page.goto(linkPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Unsubscribe" }).click();
    await expect(
      page.getByRole("heading", {
        level: 1,
        name: "This unsubscribe link no longer works.",
      }),
    ).toBeFocused();
  });

  test("a signed in member is not redirected either", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: signedIn,
    });
    api.set("GET /v1/email/unsubscribe", { status: 200, body: subscribed });
    await page.goto(linkPath);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Unsubscribe from Product news?" }),
    ).toBeVisible();
    await expect(page).toHaveURL(/\/console\/unsubscribe\//);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds nothing on each state in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/email/unsubscribe", { status: 200, body: subscribed });
      api.set("POST /v1/email/unsubscribe", {
        status: 200,
        body: { ...subscribed, subscribed: false },
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(linkPath);
      await hydrated(page);
      await expect(page.locator("html")).toHaveAttribute(
        "data-theme",
        colorScheme,
      );
      await expect(
        page.getByRole("button", { name: "Unsubscribe" }),
      ).toBeVisible();
      await axe(page);

      await page.getByRole("button", { name: "Unsubscribe" }).click();
      await expect(
        page.getByRole("heading", {
          name: "You're unsubscribed from Product news.",
        }),
      ).toBeVisible();
      await axe(page);

      await page.goto(path("/unsubscribe/"));
      await hydrated(page);
      await expect(
        page.getByRole("heading", {
          name: "This unsubscribe link no longer works.",
        }),
      ).toBeVisible();
      await axe(page);
    });
  }
});
