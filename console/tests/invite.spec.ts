import { AxeBuilder } from "./axe";

import type { InvitationPreview } from "@orvano/management";

import { expect, problem, signedIn, test } from "./fixtures";
import { hydrated, path, tabKey } from "./helpers";

const token = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG";

const preview: InvitationPreview = {
  email: "grace@example.com",
  role: "developer",
  organization: { name: "Acme" },
  invited_by_name: "Ada Lovelace",
  expires_at: "2026-12-08T10:00:00.000000Z",
};

const joined = {
  ...signedIn,
  account: {
    ...signedIn.account,
    email: "grace@example.com",
    name: "Grace Hopper",
  },
  organization: null,
  role: null,
  access: "pending" as const,
};

const invitePath = `${path("/invite/")}#${token}`;

test.describe("invite page", () => {
  test.beforeEach(({ api }) => {
    api.signedOut();
    api.set("GET /v1/invitation", { status: 200, body: preview });
  });

  test("shows who invited you, the organization, the role and the email, and keeps the token out of the address bar", async ({
    page,
    api,
  }) => {
    await page.goto(invitePath);
    await hydrated(page);

    await expect(
      page.getByRole("heading", { name: "Join Acme on Orvano" }),
    ).toBeVisible();
    await expect(
      page.getByText("Ada Lovelace invited you as a developer."),
    ).toBeVisible();
    await expect(page.getByLabel("Email")).toHaveValue("grace@example.com");
    await expect(page).toHaveURL(/\/console\/invite\/$/);
    expect(
      api.sent("GET /v1/invitation")[0].headers["orvano-invitation-token"],
    ).toBe(token);
    expect(new URL(page.url()).search).toBe("");
  });

  test("a reload before joining keeps the link working", async ({
    page,
    api,
  }) => {
    await page.goto(invitePath);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Join Acme on Orvano" }),
    ).toBeVisible();

    await page.reload();
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Join Acme on Orvano" }),
    ).toBeVisible();
    expect(
      api.sent("GET /v1/invitation").at(-1)?.headers["orvano-invitation-token"],
    ).toBe(token);
  });

  test("joining goes through finishing setup to the Projects page", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/invitation/accept", { status: 201, body: joined });
    await page.goto(invitePath);
    await hydrated(page);

    await page.getByLabel("Your name").fill("Grace Hopper");
    await page.getByLabel("Password", { exact: true }).fill("short");
    await page.getByRole("button", { name: "Join" }).click();
    await expect(page.getByText("Use at least 12 characters.")).toBeVisible();

    await page
      .getByLabel("Password", { exact: true })
      .fill("another horse battery staple");
    await page
      .getByLabel("Confirm password")
      .fill("another horse battery staple");
    api.set(
      "GET /v1/account/session",
      { status: 200, body: joined },
      { status: 200, body: { ...signedIn, role: "developer" } },
    );
    await page.getByRole("button", { name: "Join" }).click();

    await expect(
      page.getByRole("heading", { name: "Finishing setup" }),
    ).toBeVisible();
    await expect(page).toHaveURL(/\/console\/$/);
    expect(api.sent("POST /v1/invitation/accept")[0].body).toEqual({
      token,
      name: "Grace Hopper",
      password: "another horse battery staple",
    });
    await expect(
      page.getByRole("heading", { name: "Finishing setup" }),
    ).toHaveCount(0, { timeout: 5000 });
  });

  test("a missing link says it isn't valid, with a way to sign in", async ({
    page,
  }) => {
    await page.goto(path("/invite/"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "This invite link isn't valid" }),
    ).toBeVisible();
    await expect(
      page.getByText("If you already joined, sign in."),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "Go to sign in" }),
    ).toBeVisible();
  });

  test("an invalid link says to ask an admin", async ({ page, api }) => {
    api.set(
      "GET /v1/invitation",
      problem(
        404,
        "invitation.invalid",
        "This invite link matches no invitation.",
      ),
    );
    await page.goto(invitePath);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "This invite link isn't valid" }),
    ).toBeVisible();
    await expect(page.getByText("Ask an admin for a new link.")).toBeVisible();
  });

  test("an expired link says to ask an admin", async ({ page, api }) => {
    api.set(
      "GET /v1/invitation",
      problem(410, "invitation.expired", "This invite link expired."),
    );
    await page.goto(invitePath);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "This invite link has expired" }),
    ).toBeVisible();
    await expect(page.getByText("Ask an admin for a new link.")).toBeVisible();
  });

  test("a lost accept answer lands on the invalid message with sign in", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/invitation/accept",
      problem(
        409,
        "idempotency.response_unavailable",
        "The answer to this request is not kept.",
      ),
    );
    await page.goto(invitePath);
    await hydrated(page);
    await page.getByLabel("Your name").fill("Grace Hopper");
    await page
      .getByLabel("Password", { exact: true })
      .fill("another horse battery staple");
    await page
      .getByLabel("Confirm password")
      .fill("another horse battery staple");
    await page.getByRole("button", { name: "Join" }).click();

    await expect(
      page.getByRole("heading", { name: "This invite link isn't valid" }),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "Go to sign in" }),
    ).toBeVisible();
  });

  test("an email that has an account says to sign in instead", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/invitation/accept",
      problem(
        409,
        "invitation.email_taken",
        "An account with this email exists already.",
      ),
    );
    await page.goto(invitePath);
    await hydrated(page);
    await page.getByLabel("Your name").fill("Grace Hopper");
    await page
      .getByLabel("Password", { exact: true })
      .fill("another horse battery staple");
    await page
      .getByLabel("Confirm password")
      .fill("another horse battery staple");
    await page.getByRole("button", { name: "Join" }).click();

    await expect(
      page.getByRole("heading", {
        name: "An account with this email already exists",
      }),
    ).toBeVisible();
    await expect
      .poll(() => page.evaluate(() => sessionStorage.getItem("orvano.invite")))
      .toBeNull();
    await expect(page.getByText("Sign in instead.")).toBeVisible();
  });

  test("signed in already, it says joining signs that account out here, and stays on the page", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    await page.goto(invitePath);
    await hydrated(page);
    await expect(page.getByText("You're signed in as")).toContainText(
      "ada@example.com",
    );
    await expect(page).toHaveURL(/\/console\/invite\/$/);
  });

  test("works by keyboard alone and has no axe violations", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/invitation/accept", { status: 201, body: joined });
    await page.goto(invitePath);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Join Acme on Orvano" }),
    ).toBeVisible();
    expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);

    await page.getByLabel("Your name").focus();
    await page.keyboard.type("Grace Hopper");
    await page.keyboard.press(tabKey());
    await page.keyboard.type("another horse battery staple");
    await page.keyboard.press(tabKey());
    await page.keyboard.type("another horse battery staple");
    await page.keyboard.press("Enter");
    await expect
      .poll(() => api.sent("POST /v1/invitation/accept").length)
      .toBe(1);
  });

  test("over plain HTTP outside localhost it shows the HTTPS message", async ({
    page,
  }) => {
    await page.addInitScript(() =>
      Object.defineProperty(window, "isSecureContext", { value: false }),
    );
    await page.goto(invitePath);
    await hydrated(page);
    await expect(page.getByText("This page needs HTTPS")).toBeVisible();
    await expect(page.getByLabel("Your name")).toHaveCount(0);
  });
});
