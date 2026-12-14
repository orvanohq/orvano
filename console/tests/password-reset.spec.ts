import AxeBuilder from "@axe-core/playwright";

import { expect, problem, signedIn, test } from "./fixtures";
import { hydrated, path } from "./helpers";

const token = `orc_${"7".repeat(48)}`;
const resetPath = `${path("/reset-password/")}#${token}`;
const newPassword = "quiet harbor compass 17";

const notConfigured = problem(
  409,
  "account.email_not_configured",
  "This instance has no SMTP settings, so it cannot email a reset link.",
  {
    hint: "Ask an admin to set up SMTP in Instance settings, or reset the password on the server with the account reset-password command.",
  },
);

const invalid = problem(
  400,
  "account.reset_token_invalid",
  "The reset link is not valid.",
);

test.describe("sign in, forgot password link", () => {
  test("leads to the forgot password page and keeps next", async ({
    page,
    api,
  }) => {
    api.signedOut();
    await page.goto(`${path("/sign-in/")}?next=%2Fconsole%2Fmembers%2F`);
    await hydrated(page);
    await page.getByRole("link", { name: "Forgot your password?" }).click();
    await expect(
      page.getByRole("heading", { name: "Reset your password" }),
    ).toBeVisible();
    await expect(page).toHaveURL(
      /\/console\/forgot-password\/\?next=%2Fconsole%2Fmembers%2F$/,
    );
  });
});

test.describe("forgot password page", () => {
  test.beforeEach(({ api }) => {
    api.signedOut();
  });

  test("sends the link and says so in words that fit any email", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/account/password/recovery", { status: 202 });
    await page.goto(path("/forgot-password/"));
    await hydrated(page);

    await page.getByRole("button", { name: "Send reset link" }).click();
    await expect(page.getByText("Enter your email.")).toBeVisible();

    await page.getByLabel("Email").fill("  grace@example.com ");
    await page.getByRole("button", { name: "Send reset link" }).click();
    await expect(page.getByRole("main").getByRole("status")).toHaveText(
      "If an account uses grace@example.com, we sent a link to reset its password. The link works for a limited time.",
    );
    expect(api.sent("POST /v1/account/password/recovery")[0].body).toEqual({
      email: "grace@example.com",
    });
    await expect(
      page.getByRole("button", { name: "Send reset link" }),
    ).toHaveCount(0);

    await page.getByRole("link", { name: "Back to sign in" }).click();
    await expect(page.getByRole("heading", { name: "Sign in" })).toBeVisible();
  });

  test("without SMTP it explains and links to the server reset", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/account/password/recovery", notConfigured);
    await page.goto(path("/forgot-password/"));
    await hydrated(page);
    await page.getByLabel("Email").fill("grace@example.com");
    await page.getByRole("button", { name: "Send reset link" }).click();

    const alert = page
      .getByRole("alert")
      .filter({ hasText: "Email isn't set up on this instance" });
    await expect(alert).toContainText("Email isn't set up on this instance");
    await expect(alert).toContainText("reset the password on the server");
    await expect(
      alert.getByRole("link", { name: "How to reset it on the server" }),
    ).toHaveAttribute("href", /\/docs\/start\/account-emails\/$/);
  });

  test("a bad email shows on the field", async ({ page, api }) => {
    api.set(
      "POST /v1/account/password/recovery",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "email",
            code: "invalid_format",
            detail: "Enter an email like name@example.com.",
          },
        ],
      }),
    );
    await page.goto(path("/forgot-password/"));
    await hydrated(page);
    await page.getByLabel("Email").fill("grace");
    await page.getByRole("button", { name: "Send reset link" }).click();
    await expect(
      page.getByText("Enter an email like name@example.com."),
    ).toBeVisible();
  });

  test("signed in, it stays on the page", async ({ page, api }) => {
    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    await page.goto(path("/forgot-password/"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Reset your password" }),
    ).toBeVisible();
    await expect(page).toHaveURL(/\/console\/forgot-password\/$/);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`works by keyboard alone and has no axe violations (${colorScheme})`, async ({
      page,
      api,
    }) => {
      api.set("POST /v1/account/password/recovery", { status: 202 });
      await page.emulateMedia({ colorScheme });
      await page.goto(path("/forgot-password/"));
      await hydrated(page);
      expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);

      await page.getByLabel("Email").focus();
      await page.keyboard.type("grace@example.com");
      await page.keyboard.press("Enter");
      await expect(page.getByRole("main").getByRole("status")).toBeVisible();
      expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
    });
  }

  test("over plain HTTP outside localhost it shows the HTTPS message", async ({
    page,
  }) => {
    await page.addInitScript(() =>
      Object.defineProperty(window, "isSecureContext", { value: false }),
    );
    await page.goto(path("/forgot-password/"));
    await hydrated(page);
    await expect(page.getByText("This page needs HTTPS")).toBeVisible();
    await expect(page.getByLabel("Email")).toHaveCount(0);
  });
});

test.describe("reset password page", () => {
  test.beforeEach(({ api }) => {
    api.signedOut();
  });

  test("sets the password, keeps the token out of the address bar, and signs in", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/account/password/reset", { status: 201, body: signedIn });
    await page.goto(resetPath);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Choose a new password" }),
    ).toBeVisible();
    await expect(page).toHaveURL(/\/console\/reset-password\/$/);

    await page.getByLabel("New password", { exact: true }).fill("short");
    await page.getByRole("button", { name: "Set password" }).click();
    await expect(page.getByText("Use at least 12 characters.")).toBeVisible();

    await page.getByLabel("New password", { exact: true }).fill(newPassword);
    await page.getByLabel("Confirm new password").fill("something else here");
    await page.getByRole("button", { name: "Set password" }).click();
    await expect(page.getByText("The two passwords differ.")).toBeVisible();

    await page.getByLabel("Confirm new password").fill(newPassword);
    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    await page.getByRole("button", { name: "Set password" }).click();
    await expect(page).toHaveURL(/\/console\/$/);
    expect(api.sent("POST /v1/account/password/reset")[0].body).toEqual({
      token,
      password: newPassword,
    });
    expect(
      await page.evaluate(() => window.sessionStorage.getItem("orvano.reset")),
    ).toBeNull();
  });

  test("a reload before resetting keeps the link working", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/account/password/reset", { status: 201, body: signedIn });
    await page.goto(resetPath);
    await hydrated(page);
    await page.reload();
    await hydrated(page);
    await page.getByLabel("New password", { exact: true }).fill(newPassword);
    await page.getByLabel("Confirm new password").fill(newPassword);
    await page.getByRole("button", { name: "Set password" }).click();
    await expect
      .poll(() => api.sent("POST /v1/account/password/reset").length)
      .toBe(1);
    expect(api.sent("POST /v1/account/password/reset")[0].body).toMatchObject({
      token,
    });
  });

  test("a missing link says it isn't valid, with a way to a new one", async ({
    page,
  }) => {
    await page.goto(path("/reset-password/"));
    await hydrated(page);
    await expect(
      page.getByRole("alert").filter({
        hasText:
          "This reset link isn't valid or has expired. Ask for a new one.",
      }),
    ).toBeVisible();
    await page.getByRole("link", { name: "Get a new reset link" }).click();
    await expect(
      page.getByRole("heading", { name: "Reset your password" }),
    ).toBeVisible();
  });

  test("an invalid or expired link says so and forgets the token", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/account/password/reset", invalid);
    await page.goto(resetPath);
    await hydrated(page);
    await page.getByLabel("New password", { exact: true }).fill(newPassword);
    await page.getByLabel("Confirm new password").fill(newPassword);
    await page.getByRole("button", { name: "Set password" }).click();
    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "This reset link isn't valid or has expired." }),
    ).toBeVisible();
    await expect(
      page.getByText("If you already reset your password, sign in."),
    ).toHaveCount(0);
    expect(
      await page.evaluate(() => window.sessionStorage.getItem("orvano.reset")),
    ).toBeNull();
  });

  test("a lost answer also says to sign in if it already worked", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/account/password/reset",
      problem(
        409,
        "idempotency.response_unavailable",
        "The first answer to this request is not kept.",
      ),
    );
    await page.goto(resetPath);
    await hydrated(page);
    await page.getByLabel("New password", { exact: true }).fill(newPassword);
    await page.getByLabel("Confirm new password").fill(newPassword);
    await page.getByRole("button", { name: "Set password" }).click();
    await expect(
      page.getByText("If you already reset your password, sign in."),
    ).toBeVisible();
  });

  test("a weak password shows on the field and keeps the link", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/account/password/reset",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "password",
            code: "breached",
            detail:
              "This password appears in known data breaches. Choose another.",
          },
        ],
      }),
    );
    await page.goto(resetPath);
    await hydrated(page);
    await page.getByLabel("New password", { exact: true }).fill(newPassword);
    await page.getByLabel("Confirm new password").fill(newPassword);
    await page.getByRole("button", { name: "Set password" }).click();
    await expect(
      page.getByText("This password appears in known data breaches."),
    ).toBeVisible();
    expect(
      await page.evaluate(() => window.sessionStorage.getItem("orvano.reset")),
    ).toBe(token);
  });

  test("too many tries says how long to wait", async ({ page, api }) => {
    api.set(
      "POST /v1/account/password/reset",
      problem(
        429,
        "auth.token_lookups_limited",
        "Too many links that do not work from this address.",
        {},
        { "Retry-After": "30" },
      ),
    );
    await page.goto(resetPath);
    await hydrated(page);
    await page.getByLabel("New password", { exact: true }).fill(newPassword);
    await page.getByLabel("Confirm new password").fill(newPassword);
    await page.getByRole("button", { name: "Set password" }).click();
    const alert = page
      .getByRole("alert")
      .filter({ hasText: "Too many attempts" });
    await expect(alert).toContainText("30 seconds");
  });

  test("signed in already, it says resetting signs that account out here, and stays on the page", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    await page.goto(resetPath);
    await hydrated(page);
    await expect(page.getByText("You're signed in as")).toContainText(
      "ada@example.com",
    );
    await expect(page).toHaveURL(/\/console\/reset-password\/$/);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`works by keyboard alone and has no axe violations (${colorScheme})`, async ({
      page,
      api,
    }) => {
      api.set("POST /v1/account/password/reset", {
        status: 201,
        body: signedIn,
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(resetPath);
      await hydrated(page);
      await expect(
        page.getByRole("heading", { name: "Choose a new password" }),
      ).toBeVisible();
      expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);

      await page.getByLabel("New password", { exact: true }).focus();
      await page.keyboard.type(newPassword);
      await page.keyboard.press("Tab");
      await page.keyboard.type(newPassword);
      await page.keyboard.press("Enter");
      await expect
        .poll(() => api.sent("POST /v1/account/password/reset").length)
        .toBe(1);
    });
  }

  test("over plain HTTP outside localhost it shows the HTTPS message", async ({
    page,
  }) => {
    await page.addInitScript(() =>
      Object.defineProperty(window, "isSecureContext", { value: false }),
    );
    await page.goto(resetPath);
    await hydrated(page);
    await expect(page.getByText("This page needs HTTPS")).toBeVisible();
    await expect(page.getByLabel("New password", { exact: true })).toHaveCount(
      0,
    );
  });
});
