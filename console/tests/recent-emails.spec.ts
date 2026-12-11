import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { EmailMessage } from "@orvano/management";

import { expect, page as pageOf, test } from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const auth = projectPath("/project/auth/emails/");

function email(overrides: Partial<EmailMessage>): EmailMessage {
  return {
    id: "eml_01jf8k2m4q0000000000000001" as EmailMessage["id"],
    send_id: null,
    kind: "magic_link",
    to: "ada@users.example.com",
    user_id: null,
    status: "sent",
    attempts: 1,
    error: null,
    created_at: "2026-12-06T09:41:00Z",
    updated_at: "2026-12-06T09:41:02Z",
    sent_at: "2026-12-06T09:41:02Z",
    ...overrides,
  };
}

const rows: EmailMessage[] = [
  email({}),
  email({
    id: "eml_01jf8k2m4q0000000000000002" as EmailMessage["id"],
    kind: "password_reset",
    to: "grace@users.example.com",
    status: "failed",
    attempts: 1,
    error: "550 5.1.1 Mailbox unavailable",
    sent_at: null,
  }),
  email({
    id: "eml_01jf8k2m4q0000000000000003" as EmailMessage["id"],
    kind: "passcode",
    to: "linus@users.example.com",
    status: "queued",
    attempts: 2,
    error: "Could not connect to smtp.example.com:587: Connection refused",
    sent_at: null,
  }),
];

function section(page: Page) {
  return page.getByRole("region", { name: "Recent emails" });
}

test.describe("auth, recent emails", () => {
  test("says when nothing has been sent", async ({ page }) => {
    await page.goto(auth);
    await hydrated(page);
    await expect(
      section(page).getByText("No auth emails have been sent yet."),
    ).toBeVisible();
  });

  test("lists each email with its status in words and the error under a failed or retrying row", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/messages", {
      status: 200,
      body: pageOf(rows),
    });
    await page.goto(auth);
    await hydrated(page);
    const table = section(page).getByRole("table");
    await expect(table.getByRole("columnheader")).toHaveText([
      "Time",
      "Kind",
      "To",
      "Status",
      "Attempts",
    ]);
    const sent = table.getByRole("row", { name: /ada@users\.example\.com/ });
    await expect(sent).toContainText("Magic link");
    await expect(sent).toContainText("Sent");
    const failed = table.getByRole("row", {
      name: /grace@users\.example\.com/,
    });
    await expect(failed).toContainText("Password reset");
    await expect(failed).toContainText("Failed");
    await expect(
      table.getByText("550 5.1.1 Mailbox unavailable"),
    ).toBeVisible();
    await expect(
      table.getByRole("row", { name: /linus@users\.example\.com/ }),
    ).toContainText("Retrying");
    await expect(table.getByText("Last error:")).toBeVisible();
    await expect(table.getByText("Connection refused")).toBeVisible();
    expect(api.sent("GET /v1/email/messages")[0]?.search).toContain("limit=25");
  });

  test("Load more asks for the next page with its cursor", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/email/messages",
      { status: 200, body: pageOf([rows[0]!], "next-page") },
      { status: 200, body: pageOf([rows[1]!]) },
    );
    await page.goto(auth);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Load more" }).click();
    await expect(
      section(page).getByRole("row", { name: /grace@users\.example\.com/ }),
    ).toBeVisible();
    await expect(
      section(page).getByRole("button", { name: "Load more" }),
    ).toHaveCount(0);
    expect(api.sent("GET /v1/email/messages")[1]?.search).toContain(
      "cursor=next-page",
    );
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds no violations in ${colorScheme} with a failed and a retrying email`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/email/messages", {
        status: 200,
        body: pageOf(rows),
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(auth);
      await hydrated(page);
      await expect(section(page).getByRole("table")).toBeVisible();
      const results = await new AxeBuilder({ page })
        .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
        .analyze();
      expect(
        results.violations.map((v) => ({
          id: v.id,
          nodes: v.nodes.map((n) => n.target),
        })),
      ).toEqual([]);
    });
  }
});
