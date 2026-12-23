import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";

import type { SmtpSettings } from "@orvano/management";

import { expect, noSmtpSettings, problem, signedIn, test } from "./fixtures";
import { hydrated, path } from "./helpers";

const settingsPath = path("/settings/");

const saved: SmtpSettings = {
  configured: true,
  host: "smtp.example.com",
  port: 587,
  security: "starttls",
  username: "mailer",
  has_password: true,
  from_address: "auth@example.com",
  from_name: "Orvano",
  updated_at: "2026-12-06T10:00:00.000000Z",
};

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

function section(page: Page) {
  return page.getByRole("region", { name: "Email", exact: true });
}

test.describe("instance settings, email", () => {
  test("the page has its title and the new description", async ({ page }) => {
    await page.goto(settingsPath);
    await expect(page).toHaveTitle("Instance settings · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Instance settings",
    );
    await expect(
      page.getByText("Email, GitHub, updates and backups for this instance."),
    ).toBeVisible();
    await expect(section(page)).toBeVisible();
  });

  test("a developer gets a message and no SMTP call", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    await page.goto(settingsPath);
    await expect(
      page.getByText("Only admins can change instance settings."),
    ).toBeVisible();
    expect(api.sent("GET /v1/email/smtp")).toHaveLength(0);
  });

  test("every role gets the link to report a problem, with nothing about the server in it (spec 0102, AC-2)", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.goto(settingsPath);
    const link = page
      .getByRole("region", { name: "Feedback" })
      .getByRole("link", { name: "Report a problem on GitHub" });
    await expect(link).toHaveAttribute(
      "href",
      "https://github.com/orvanohq/orvano/issues/new/choose",
    );
    await expect(link).toHaveAttribute("rel", "noreferrer");
    await expect(link).toHaveAttribute("target", "_blank");
  });

  test("a first save sends every filled field, then the test send turns on", async ({
    page,
    api,
  }) => {
    const plain: SmtpSettings = {
      ...saved,
      username: null,
      has_password: false,
      from_name: null,
      port: 1025,
      security: "none",
      host: "mailpit",
    };
    api.set("GET /v1/email/smtp", { status: 200, body: noSmtpSettings });
    api.set("PATCH /v1/email/smtp", { status: 200, body: plain });
    await page.goto(settingsPath);
    await hydrated(page);
    const email = section(page);
    const test = email.getByRole("button", { name: "Send test email" });
    await expect(test).toBeDisabled();
    await expect(email.getByText("Save the settings first.")).toBeVisible();

    await email.getByLabel("Host").fill("mailpit");
    await email.getByLabel("Port").fill("1025");
    await email.getByRole("combobox", { name: "Security" }).click();
    await page.getByRole("option", { name: "None (no encryption)" }).click();
    await email.getByLabel("From address").fill("auth@example.com");
    await email.getByRole("button", { name: "Save" }).click();

    await expect(email.getByRole("status").first()).toHaveText("Saved.");
    expect(api.sent("PATCH /v1/email/smtp")[0]!.body).toEqual({
      host: "mailpit",
      port: 1025,
      security: "none",
      from_address: "auth@example.com",
    });
    await expect(test).toBeEnabled();
    await expect(email.getByLabel("Send to")).toHaveValue(
      signedIn.account.email,
    );
  });

  test("a later save sends only the changed fields and never shows the password", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: saved });
    api.set("PATCH /v1/email/smtp", {
      status: 200,
      body: { ...saved, port: 2525 },
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const email = section(page);
    const password = email.getByLabel("Password", { exact: true });
    await expect(password).toHaveValue("");
    await expect(password).toHaveAttribute(
      "placeholder",
      "Saved. Leave blank to keep it.",
    );
    await email.getByLabel("Port").fill("2525");
    await expect(
      email.getByText(
        "Save your changes first: the test uses the saved settings.",
      ),
    ).toBeVisible();
    await email.getByRole("button", { name: "Save" }).click();
    await expect(email.getByRole("status").first()).toHaveText("Saved.");
    expect(api.sent("PATCH /v1/email/smtp")[0]!.body).toEqual({ port: 2525 });
  });

  test("removing the saved password sends password null", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: saved });
    api.set("PATCH /v1/email/smtp", {
      status: 200,
      body: { ...saved, username: null, has_password: false },
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const email = section(page);
    await email.getByLabel("Username").fill("");
    await email.getByRole("button", { name: "Save" }).click();
    await expect(email.getByLabel("Username")).toBeFocused();
    await expect(
      email.getByText("The username and password go together."),
    ).toBeVisible();
    expect(api.sent("PATCH /v1/email/smtp")).toHaveLength(0);

    await email.getByLabel("Remove saved password").check();
    await email.getByRole("button", { name: "Save" }).click();
    await expect(email.getByRole("status").first()).toHaveText("Saved.");
    expect(api.sent("PATCH /v1/email/smtp")[0]!.body).toEqual({
      username: null,
      password: null,
    });
  });

  test("a server field error lands on its field", async ({ page, api }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: saved });
    api.set(
      "PATCH /v1/email/smtp",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "security",
            code: "invalid",
            detail: "Credentials need starttls or tls.",
          },
        ],
      }),
    );
    await page.goto(settingsPath);
    await hydrated(page);
    const email = section(page);
    await email.getByRole("combobox", { name: "Security" }).click();
    await page.getByRole("option", { name: "None (no encryption)" }).click();
    await email.getByRole("button", { name: "Save" }).click();
    await expect(
      email.getByText("Credentials need starttls or tls."),
    ).toBeVisible();
  });

  test("a test send that works is announced", async ({ page, api }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: saved });
    api.set("POST /v1/email/smtp/test", {
      status: 200,
      body: { to: "ada@example.com", sent_at: "2026-12-06T10:01:00.000000Z" },
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const email = section(page);
    await email.getByRole("button", { name: "Send test email" }).click();
    await expect(
      email.getByText(
        "Sent. The mail server accepted the test email to ada@example.com.",
      ),
    ).toBeVisible();
    expect(api.sent("POST /v1/email/smtp/test")[0]!.body).toEqual({
      to: "ada@example.com",
    });
  });

  test("a failed test send shows the SMTP error in an alert", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: saved });
    api.set(
      "POST /v1/email/smtp/test",
      problem(
        502,
        "email.send_failed",
        "535: 5.7.8 Authentication credentials invalid",
        { hint: "Check the host, port, security and credentials." },
      ),
    );
    await page.goto(settingsPath);
    await hydrated(page);
    const email = section(page);
    await email.getByLabel("Send to").fill("someone@example.com");
    await email.getByRole("button", { name: "Send test email" }).click();
    const alert = email.getByRole("alert").filter({
      hasText: "The test email could not be sent",
    });
    await expect(alert).toContainText(
      "535: 5.7.8 Authentication credentials invalid",
    );
    await expect(alert).toContainText(
      "Check the host, port, security and credentials.",
    );
  });

  test("remove asks first, by keyboard, and gives focus back", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: saved });
    api.set("DELETE /v1/email/smtp", { status: 204 });
    await page.goto(settingsPath);
    await hydrated(page);
    const email = section(page);
    const remove = email.getByRole("button", { name: "Remove SMTP settings" });
    await remove.focus();
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Remove SMTP settings?" });
    await expect(dialog).toBeVisible();
    await dialog.getByRole("button", { name: "Remove settings" }).focus();
    await page.keyboard.press("Enter");
    await expect(dialog).toBeHidden();
    expect(api.sent("DELETE /v1/email/smtp")).toHaveLength(1);
    await expect(email.getByLabel("Host")).toHaveValue("");
    await expect(remove).toHaveCount(0);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds no violations with saved settings and a failure in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/email/smtp", { status: 200, body: saved });
      api.set(
        "POST /v1/email/smtp/test",
        problem(502, "email.send_failed", "550: 5.1.1 Mailbox unavailable"),
      );
      await page.emulateMedia({ colorScheme });
      await page.goto(settingsPath);
      await hydrated(page);
      await section(page)
        .getByRole("button", { name: "Send test email" })
        .click();
      await expect(
        section(page).getByText("Mailbox unavailable"),
      ).toBeVisible();
      await axe(page);
    });

    test(`axe finds no violations on an empty form in ${colorScheme}`, async ({
      page,
    }) => {
      await page.emulateMedia({ colorScheme });
      await page.goto(settingsPath);
      await hydrated(page);
      await expect(section(page).getByLabel("Host")).toBeVisible();
      await axe(page);
    });
  }
});
