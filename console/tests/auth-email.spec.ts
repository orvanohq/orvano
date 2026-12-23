import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";

import type { AuthTemplate } from "@orvano/management";

import {
  expect,
  problem,
  sampleProject,
  sampleTemplates,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const auth = projectPath("/project/auth/emails/");
const magicLink = sampleTemplates.templates[1]!;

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
  return page.getByRole("region", { name: "Email templates" });
}

test.describe("auth, email templates", () => {
  test("shows the four kinds and the first one's fields, variables and preview", async ({
    page,
    api,
  }) => {
    await page.goto(auth);
    await expect(page).toHaveTitle("Auth emails · Orvano");
    const s = section(page);
    await expect(s.getByRole("tab")).toHaveText([
      "Verification",
      "Magic link",
      "Passcode",
      "Password reset",
    ]);
    await expect(s.getByLabel("Subject")).toHaveValue(
      "Confirm your email for {{app_name}}",
    );
    await expect(s.getByText("{{link}}(required)")).toBeVisible();
    await expect(
      s.getByText(`Confirm your email for ${sampleProject.name}`),
    ).toBeVisible();
    const text = s.getByLabel("Text of the Verification email");
    await expect(text).toContainText(
      `Hello ${signedIn.account.email}, use https://example.com/auth/sample?token=sample within 15 minutes.`,
    );
    const frame = s.locator("iframe");
    await expect(frame).toHaveAttribute("sandbox", "");
    expect(await frame.getAttribute("srcdoc")).toContain("default-src 'none'");
    expect(
      api.sent("GET /v1/email/auth_templates")[0]!.headers["orvano-project"],
    ).toBe(sampleProject.id);
  });

  test("the preview follows typing and Save sends only the changed field", async ({
    page,
    api,
  }) => {
    const saved: AuthTemplate = {
      ...magicLink,
      subject: "Sign in to {{app_name}} now",
      customized: true,
      updated_at: "2026-12-06T10:00:00.000000Z",
    };
    api.set("PATCH /v1/email/auth_templates/magic_link", {
      status: 200,
      body: saved,
    });
    await page.goto(auth);
    await hydrated(page);
    const s = section(page);
    await s.getByRole("tab", { name: "Magic link" }).click();
    await s.getByLabel("Subject").fill("Sign in to {{app_name}} now");
    await expect(
      s.getByText(`Sign in to ${sampleProject.name} now`),
    ).toBeVisible();
    await s.getByRole("button", { name: "Save" }).click();
    await expect(s.getByText("Saved.")).toBeVisible();
    expect(
      api.sent("PATCH /v1/email/auth_templates/magic_link")[0]!.body,
    ).toEqual({ subject: "Sign in to {{app_name}} now" });
    await expect(
      s.getByRole("tab", { name: "Magic link Customized" }),
    ).toBeVisible();
    await expect(
      s.getByRole("button", { name: "Reset to default" }),
    ).toBeVisible();
  });

  test("a server field error lands on its field", async ({ page, api }) => {
    api.set(
      "PATCH /v1/email/auth_templates/verification",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "html",
            code: "missing_variable",
            detail:
              "The html must contain {{link}}: without it the email is useless.",
          },
        ],
      }),
    );
    await page.goto(auth);
    await hydrated(page);
    const s = section(page);
    await s.getByLabel("HTML").fill("<p>No link</p>");
    await s.getByRole("button", { name: "Save" }).click();
    await expect(s.getByText("The html must contain {{link}}")).toBeVisible();
  });

  test("switching kind with unsaved changes asks first", async ({ page }) => {
    await page.goto(auth);
    await hydrated(page);
    const s = section(page);
    await s.getByLabel("Subject").fill("Changed");
    await s.getByRole("tab", { name: "Passcode" }).click();
    const dialog = page.getByRole("dialog", {
      name: "Discard unsaved changes?",
    });
    await expect(dialog).toBeVisible();
    await dialog.getByRole("button", { name: "Cancel" }).click();
    await expect(s.getByLabel("Subject")).toHaveValue("Changed");
    await s.getByRole("tab", { name: "Passcode" }).click();
    await page
      .getByRole("dialog", { name: "Discard unsaved changes?" })
      .getByRole("button", { name: "Discard changes" })
      .click();
    await expect(s.getByLabel("Subject")).toHaveValue(
      "Your {{app_name}} code: {{code}}",
    );
  });

  test("reset asks first and goes back to the default", async ({
    page,
    api,
  }) => {
    const customized = {
      ...sampleTemplates,
      templates: sampleTemplates.templates.map((t) =>
        t.kind === "verification"
          ? {
              ...t,
              subject: "Mine",
              customized: true,
              updated_at: "2026-12-06T10:00:00.000000Z",
            }
          : t,
      ),
    };
    api.set(
      "GET /v1/email/auth_templates",
      { status: 200, body: customized },
      { status: 200, body: sampleTemplates },
    );
    api.set("DELETE /v1/email/auth_templates/verification", { status: 204 });
    await page.goto(auth);
    await hydrated(page);
    const s = section(page);
    await expect(s.getByLabel("Subject")).toHaveValue("Mine");
    await s.getByRole("button", { name: "Reset to default" }).click();
    await page
      .getByRole("dialog", { name: "Reset the Verification email?" })
      .getByRole("button", { name: "Reset to default" })
      .click();
    await expect(s.getByLabel("Subject")).toHaveValue(
      "Confirm your email for {{app_name}}",
    );
    expect(
      api.sent("DELETE /v1/email/auth_templates/verification"),
    ).toHaveLength(1);
    await expect(
      s.getByRole("button", { name: "Reset to default" }),
    ).toHaveCount(0);
  });

  test("a test send names the account email and shows the SMTP error", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/email/auth_templates/verification/test",
      {
        status: 200,
        body: {
          to: signedIn.account.email,
          sent_at: "2026-12-06T10:00:00.000000Z",
        },
      },
      problem(502, "email.send_failed", "550 5.1.1 Mailbox unavailable", {
        hint: "Check the host, port, security and credentials.",
      }),
    );
    await page.goto(auth);
    await hydrated(page);
    const s = section(page);
    await expect(s.getByText(`To ${signedIn.account.email}`)).toBeVisible();
    await s.getByRole("button", { name: "Send test email" }).click();
    await expect(
      s.getByText(
        `Sent. The mail server accepted the test email to ${signedIn.account.email}.`,
      ),
    ).toBeVisible();
    await s.getByRole("button", { name: "Send test email" }).click();
    await expect(
      s.getByRole("alert").filter({ hasText: "could not be sent" }),
    ).toContainText("550 5.1.1 Mailbox unavailable");
  });

  test("without SMTP a notice links admins to Instance settings and the test is off", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/auth_templates", {
      status: 200,
      body: { ...sampleTemplates, smtp_configured: false },
    });
    await page.goto(auth);
    await hydrated(page);
    const s = section(page);
    await expect(
      s.getByRole("link", { name: "Open the project's SMTP settings" }),
    ).toHaveAttribute("href", /\/console\/project\/email\/smtp\/\?project=/);
    await expect(
      s.getByRole("button", { name: "Send test email" }),
    ).toBeDisabled();
    await expect(s.getByText("SMTP is not set up yet.")).toBeVisible();
  });

  test("a viewer reads everything with no Save, Reset or test", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/email/auth_templates", {
      status: 200,
      body: { ...sampleTemplates, smtp_configured: false },
    });
    await page.goto(auth);
    await hydrated(page);
    const s = section(page);
    await expect(s.getByLabel("Subject")).toHaveAttribute("readonly", "");
    await expect(s.getByRole("button", { name: "Save" })).toHaveCount(0);
    await expect(
      s.getByRole("button", { name: "Send test email" }),
    ).toHaveCount(0);
    await expect(
      s.getByText("Auth emails cannot be sent until SMTP is set up"),
    ).toBeVisible();
  });

  test("the tabs work by keyboard", async ({ page }) => {
    await page.goto(auth);
    await hydrated(page);
    const s = section(page);
    await s.getByRole("tab", { name: "Verification" }).focus();
    await page.keyboard.press("ArrowRight");
    await expect(s.getByRole("tab", { name: "Magic link" })).toBeFocused();
    await expect(s.getByLabel("Subject")).toHaveValue(
      "Your sign in link for {{app_name}}",
    );
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds no violations in ${colorScheme}, with the SMTP notice and a failed test`, async ({
      page,
      api,
    }) => {
      api.set(
        "POST /v1/email/auth_templates/verification/test",
        problem(502, "email.send_failed", "550 5.1.1 Mailbox unavailable"),
      );
      await page.emulateMedia({ colorScheme });
      await page.goto(auth);
      await hydrated(page);
      await section(page)
        .getByRole("button", { name: "Send test email" })
        .click();
      await expect(
        section(page).getByText("Mailbox unavailable"),
      ).toBeVisible();
      await axe(page);
    });

    test(`axe finds no violations in ${colorScheme} without SMTP`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/email/auth_templates", {
        status: 200,
        body: { ...sampleTemplates, smtp_configured: false },
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(auth);
      await hydrated(page);
      await expect(section(page).getByLabel("Subject")).toBeVisible();
      await axe(page);
    });
  }
});
