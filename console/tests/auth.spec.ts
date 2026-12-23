import { AxeBuilder } from "./axe";

import { expect, problem, signedIn, test, unauthorized } from "./fixtures";
import { hydrated, path, tabKey } from "./helpers";

const created = (body = signedIn) => ({
  status: 201,
  body,
  headers: { Location: "/v1/account/session" },
});

async function axe(page: import("@playwright/test").Page) {
  const results = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
    .analyze();
  return results.violations.map((v) => ({
    id: v.id,
    nodes: v.nodes.map((n) => n.target),
  }));
}

test.describe("the session gate", () => {
  test("an unclaimed instance leads every page to setup", async ({
    page,
    api,
  }) => {
    api.signedOut(false);
    await page.goto(path("/members/"));
    await expect(page).toHaveURL(/\/console\/setup\/$/);
    await expect(
      page.getByRole("heading", { level: 1, name: "Set up Orvano" }),
    ).toBeVisible();
  });

  test("signed out, a page leads to sign in with next, and sign in returns there", async ({
    page,
    api,
  }) => {
    api.signedOut();
    await page.goto(path("/members/"));
    await expect(page).toHaveURL(
      /\/console\/sign-in\/\?next=%2Fconsole%2Fmembers%2F$/,
    );

    api.set("POST /v1/account/sessions", created());
    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    await page.getByLabel("Email").fill("ada@example.com");
    await page.getByLabel("Password").fill("correct horse battery");
    await page.getByRole("button", { name: "Sign in" }).click();

    await expect(page).toHaveURL(/\/console\/members\/$/);
    expect(api.sent("POST /v1/account/sessions")[0].body).toEqual({
      email: "ada@example.com",
      password: "correct horse battery",
    });
  });

  // AC-16: safeNext accepts only a path under /console/, never one starting with // or holding a backslash.
  for (const next of [
    "//evil.example/",
    "/other/",
    "https://evil.example/console/",
    "/console/\\evil.example/",
    "/console//evil.example/",
  ]) {
    test(`next ${next} is refused and leads to the Projects page`, async ({
      page,
      api,
    }) => {
      api.signedOut();
      api.set("POST /v1/account/sessions", created());
      await page.goto(`${path("/sign-in/")}?next=${encodeURIComponent(next)}`);
      await hydrated(page);
      api.set("GET /v1/account/session", { status: 200, body: signedIn });
      await page.getByLabel("Email").fill("ada@example.com");
      await page.getByLabel("Password").fill("correct horse battery");
      await page.getByRole("button", { name: "Sign in" }).click();
      await expect(page).toHaveURL("http://localhost:3100/console/");
    });
  }

  test("signed in, the entry pages lead to the Projects page", async ({
    page,
  }) => {
    await page.goto(path("/sign-in/"));
    await expect(page).toHaveURL("http://localhost:3100/console/");
    await page.goto(path("/setup/"));
    await expect(page).toHaveURL("http://localhost:3100/console/");
  });

  test("after the claim, finishing setup shows until the organization exists", async ({
    page,
    api,
  }) => {
    api.signedOut(false);
    const fresh = {
      ...signedIn,
      organization: null,
      role: null,
      access: "pending" as const,
    };
    api.set("POST /v1/setup/claim", created(fresh));
    await page.goto(path("/setup/"));
    await hydrated(page);

    api.set(
      "GET /v1/account/session",
      { status: 200, body: fresh },
      { status: 200, body: fresh },
      { status: 200, body: signedIn },
    );
    await page
      .getByLabel("Setup token")
      .fill("7QK2 M4XR 9D0B ZT6W 3HNP 8VGS 1CJE 5FYA");
    await page.getByLabel("Your name").fill("Ada Lovelace");
    await page.getByLabel("Email").fill("ada@example.com");
    await page
      .getByLabel("Password", { exact: true })
      .fill("correct horse battery");
    await page.getByLabel("Confirm password").fill("correct horse battery");
    await page.getByLabel("Organization name").fill("Acme");
    await page.getByRole("button", { name: "Set up Orvano" }).click();

    await expect(
      page.getByRole("heading", { name: "Finishing setup" }),
    ).toBeVisible();
    // Spec 0091, AC-20: a new instance opens on its setup check.
    await expect(page).toHaveURL(/\/console\/setup-check\/$/, {
      timeout: 10_000,
    });
    await expect(
      page.getByRole("heading", { level: 1, name: "Your server is set up" }),
    ).toBeVisible();
    expect(api.sent("POST /v1/setup/claim")[0].body).toMatchObject({
      organization_name: "Acme",
      email: "ada@example.com",
    });
  });

  // AC-16: the organization never appears; after 30 seconds of polling the gate says how to repair it.
  test("finishing setup gives up after 30 seconds and says to restart orvano", async ({
    page,
    api,
  }) => {
    await page.clock.install();
    const fresh = {
      ...signedIn,
      organization: null,
      role: null,
      access: "pending" as const,
    };
    api.set("GET /v1/account/session", { status: 200, body: fresh });
    await page.goto(path("/"));
    await expect(
      page.getByRole("heading", { name: "Finishing setup" }),
    ).toBeVisible();

    await page.clock.runFor(10_000);
    await expect(
      page.getByRole("heading", { name: "Finishing setup" }),
    ).toBeVisible();
    await page.clock.runFor(21_000);

    await expect(
      page.getByRole("heading", { name: "Setup did not finish" }),
    ).toBeVisible();
    await expect(
      page
        .getByRole("region", { name: "Setup did not finish" })
        .getByRole("alert"),
    ).toContainText("docker compose logs orvano");
    expect(api.sent("GET /v1/account/session").length).toBeGreaterThan(10);
    expect(await axe(page)).toEqual([]);
  });

  // AC-16: a 429 from the session read is the same "can't reach Orvano" state, waiting for Retry-After.
  test("a 429 shows can't reach Orvano and retries after Retry-After", async ({
    page,
    api,
  }) => {
    await page.clock.install();
    api.set(
      "GET /v1/account/session",
      problem(
        429,
        "rate_limit.exceeded",
        "Too many requests.",
        {},
        { "Retry-After": "45" },
      ),
    );
    await page.goto(path("/"));
    await expect(
      page.getByRole("heading", { name: "Can't reach Orvano" }),
    ).toBeVisible();
    await expect(
      page.getByText("Orvano is receiving too many requests right now."),
    ).toBeVisible();
    await expect(page.getByRole("main").getByRole("status")).toContainText(
      "Trying again in 45 seconds.",
    );

    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    const reads = api.sent("GET /v1/account/session").length;
    // Not after the default 2 seconds: the gate waits for Retry-After.
    await page.clock.runFor(30_000);
    await expect(
      page.getByRole("heading", { name: "Can't reach Orvano" }),
    ).toBeVisible();
    expect(api.sent("GET /v1/account/session")).toHaveLength(reads);

    await page.clock.runFor(20_000);
    await expect(
      page.getByRole("heading", { level: 1, name: "Projects" }),
    ).toBeVisible();
  });

  for (const [name, answer] of [
    ["a 503", problem(503, "service.unavailable", "Starting.")],
    ["a network error", "network" as const],
  ] as const) {
    test(`${name} shows can't reach Orvano, and retry recovers`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/account/session", answer);
      await page.goto(path("/"));
      await expect(
        page.getByRole("heading", { name: "Can't reach Orvano" }),
      ).toBeVisible();
      await expect(page.getByRole("main").getByRole("status")).toContainText(
        "Trying again in",
      );

      api.set("GET /v1/account/session", { status: 200, body: signedIn });
      await page.getByRole("button", { name: "Retry now" }).click();
      await expect(
        page.getByRole("heading", { level: 1, name: "Projects" }),
      ).toBeVisible();
    });
  }
});

test.describe("the entry screens", () => {
  test("setup checks the fields before sending and shows the server's field errors", async ({
    page,
    api,
  }) => {
    api.signedOut(false);
    await page.goto(path("/setup/"));
    await hydrated(page);

    await page.getByRole("button", { name: "Set up Orvano" }).click();
    await expect(page.getByLabel("Setup token")).toBeFocused();
    await expect(
      page.getByText("Enter the setup token from the logs."),
    ).toBeVisible();
    expect(api.sent("POST /v1/setup/claim")).toHaveLength(0);

    api.set(
      "POST /v1/setup/claim",
      problem(400, "request.validation_failed", "1 field failed validation.", {
        errors: [
          {
            in: "body",
            field: "email",
            code: "invalid_format",
            detail: "An email has exactly one @ with text on both sides.",
          },
        ],
      }),
    );
    await page.getByLabel("Setup token").fill("7QK2");
    await page.getByLabel("Your name").fill("Ada");
    await page.getByLabel("Email").fill("ada@example.com");
    await page
      .getByLabel("Password", { exact: true })
      .fill("correct horse battery");
    await page.getByLabel("Confirm password").fill("correct horse battery");
    await page.getByLabel("Organization name").fill("Acme");
    await page.getByRole("button", { name: "Set up Orvano" }).click();

    await expect(
      page.getByText("An email has exactly one @ with text on both sides."),
    ).toBeVisible();
    await expect(page.getByLabel("Email")).toBeFocused();
    await expect(page.getByLabel("Email")).toHaveAttribute(
      "aria-invalid",
      "true",
    );
  });

  test("a wrong setup token is shown on its field", async ({ page, api }) => {
    api.signedOut(false);
    api.set(
      "POST /v1/setup/claim",
      problem(403, "setup.token_invalid", "The setup token does not match."),
    );
    await page.goto(path("/setup/"));
    await hydrated(page);
    await page.getByLabel("Setup token").fill("WRONG");
    await page.getByLabel("Your name").fill("Ada");
    await page.getByLabel("Email").fill("ada@example.com");
    await page
      .getByLabel("Password", { exact: true })
      .fill("correct horse battery");
    await page.getByLabel("Confirm password").fill("correct horse battery");
    await page.getByLabel("Organization name").fill("Acme");
    await page.getByRole("button", { name: "Set up Orvano" }).click();

    await expect(
      page.getByRole("alert").filter({ hasText: "The setup token is wrong" }),
    ).toBeVisible();
    await expect(page.getByLabel("Setup token")).toBeFocused();
  });

  test("sign in explains a wrong password and the throttle's wait", async ({
    page,
    api,
  }) => {
    api.signedOut();
    api.set(
      "POST /v1/account/sessions",
      problem(
        401,
        "auth.invalid_credentials",
        "The email or the password is wrong.",
      ),
      problem(
        429,
        "auth.sign_in_throttled",
        "Too many.",
        {},
        { "Retry-After": "900" },
      ),
    );
    await page.goto(path("/sign-in/"));
    await hydrated(page);
    await page.getByLabel("Email").fill("ada@example.com");
    await page.getByLabel("Password").fill("not it at all");
    await page.getByRole("button", { name: "Sign in" }).click();
    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "The email or the password is wrong" }),
    ).toBeVisible();
    await expect(page.getByLabel("Password")).toHaveValue("");

    await page.getByLabel("Password").fill("not it again");
    await page.getByRole("button", { name: "Sign in" }).click();
    await expect(
      page.getByRole("alert").filter({ hasText: "about 15 minutes" }),
    ).toBeVisible();
  });

  for (const route of ["/setup/", "/sign-in/"]) {
    test(`${route} says HTTPS is needed on a page that is not a secure context`, async ({
      page,
      api,
    }) => {
      api.signedOut(route === "/sign-in/");
      await page.addInitScript(() =>
        Object.defineProperty(window, "isSecureContext", { get: () => false }),
      );
      await page.goto(path(route));
      await hydrated(page);
      await expect(page.getByText("This page needs HTTPS")).toBeVisible();
      await expect(page.getByRole("textbox")).toHaveCount(0);
    });

    test(`${route} passes axe`, async ({ page, api }) => {
      api.signedOut(route === "/sign-in/");
      await page.goto(path(route));
      await hydrated(page);
      expect(await axe(page)).toEqual([]);
    });
  }

  test("sign in works with the keyboard alone", async ({ page, api }) => {
    api.signedOut();
    api.set("POST /v1/account/sessions", created());
    await page.goto(path("/sign-in/"));
    await hydrated(page);
    api.set("GET /v1/account/session", { status: 200, body: signedIn });

    await page.getByLabel("Email").focus();
    await page.keyboard.type("ada@example.com");
    await page.keyboard.press(tabKey());
    await page.keyboard.type("correct horse battery");
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL("http://localhost:3100/console/");
  });

  test("setup works with the keyboard alone", async ({ page, api }) => {
    api.signedOut(false);
    api.set("POST /v1/setup/claim", created());
    await page.goto(path("/setup/"));
    await hydrated(page);

    await page.getByLabel("Setup token").focus();
    for (const value of [
      "7QK2",
      "Ada Lovelace",
      "ada@example.com",
      "correct horse battery",
      "correct horse battery",
      "Acme",
    ]) {
      await page.keyboard.type(value);
      await page.keyboard.press(tabKey());
    }
    await expect(
      page.getByRole("button", { name: "Set up Orvano" }),
    ).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL("http://localhost:3100/console/setup-check/");
  });
});

test.describe("the account menu", () => {
  test("shows the account and passes axe while open", async ({ page }) => {
    await page.goto(path("/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Account: Ada Lovelace" }).click();
    await expect(page.getByRole("menu")).toContainText("ada@example.com");
    expect(await axe(page)).toEqual([]);
  });

  for (const [name, answer] of [
    ["204", { status: 204 }],
    ["401", unauthorized],
  ] as const) {
    test(`sign out answering ${name} leads to sign in`, async ({
      page,
      api,
    }) => {
      api.set("DELETE /v1/account/session", answer);
      await page.goto(path("/members/"));
      await hydrated(page);
      api.set("GET /v1/account/session", unauthorized);
      await page.getByRole("button", { name: "Account: Ada Lovelace" }).click();
      await page
        .getByRole("menuitem", { name: "Sign out", exact: true })
        .click();

      await expect(page).toHaveURL(/\/console\/sign-in\//);
      expect(
        api.sent("DELETE /v1/account/session")[0].headers["orvano-csrf"],
      ).toBe("csrf-token-for-tests");
    });
  }

  test("a 401 from any call leads to sign in, reading the session once more", async ({
    page,
    api,
  }) => {
    await page.goto(path("/members/"));
    await hydrated(page);
    const before = api.sent("GET /v1/account/session").length;
    // The session ended on another device: every call now answers 401.
    api.set("GET /v1/account/session", unauthorized);
    api.set("GET /v1/projects", unauthorized);
    await page.getByRole("link", { name: "Projects" }).first().click();
    await expect(page).toHaveURL(/\/console\/sign-in\//);
    await page.waitForTimeout(500);
    expect(
      api.sent("GET /v1/account/session").length - before,
    ).toBeLessThanOrEqual(2);
  });

  test("sign out everywhere asks first", async ({ page, api }) => {
    api.set("DELETE /v1/account/sessions", { status: 204 });
    await page.goto(path("/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Account: Ada Lovelace" }).click();
    await page.getByRole("menuitem", { name: "Sign out everywhere" }).click();
    const dialog = page.getByRole("dialog", { name: "Sign out everywhere?" });
    await expect(dialog).toBeVisible();
    expect(await axe(page)).toEqual([]);

    api.set("GET /v1/account/session", unauthorized);
    await dialog.getByRole("button", { name: "Sign out everywhere" }).click();
    await expect(page).toHaveURL(/\/console\/sign-in\//);
  });

  test("changes the password and reads the session again", async ({
    page,
    api,
  }) => {
    api.set("PATCH /v1/account", {
      status: 200,
      body: {
        id: signedIn.account.id,
        email: "ada@example.com",
        name: "Ada Lovelace",
        created_at: "2026-12-01T10:00:00.000000Z",
        updated_at: "2026-12-01T10:00:00.000000Z",
        password_changed_at: "2026-12-01T11:00:00.000000Z",
      },
    });
    await page.goto(path("/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Account: Ada Lovelace" }).click();
    await page.getByRole("menuitem", { name: "Change password" }).click();
    const dialog = page.getByRole("dialog", { name: "Change password" });
    await dialog.getByLabel("Current password").fill("correct horse battery");
    await dialog
      .getByLabel("New password", { exact: true })
      .fill("a brand new long password");
    await dialog
      .getByLabel("Confirm new password")
      .fill("a brand new long password");
    const reads = api.sent("GET /v1/account/session").length;
    await dialog.getByRole("button", { name: "Change password" }).click();

    await expect(dialog.getByRole("status")).toContainText("Done");
    expect(api.sent("PATCH /v1/account")[0].body).toEqual({
      current_password: "correct horse battery",
      new_password: "a brand new long password",
    });
    await expect
      .poll(() => api.sent("GET /v1/account/session").length)
      .toBeGreaterThan(reads);
  });
});
