import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { AccountEmailMessage } from "@orvano/management";

import { expect, page as pageOf, test } from "./fixtures";
import { hydrated, path } from "./helpers";

const settings = path("/settings/");

function email(overrides: Partial<AccountEmailMessage>): AccountEmailMessage {
  return {
    id: "eml_01jf8k2m4q0000000000000001",
    kind: "invitation",
    to: "grace@example.com",
    account_id: null,
    invitation_id: "inv_01jf8k2m4q0000000000000001",
    status: "sent",
    attempts: 1,
    error: null,
    created_at: "2026-12-06T09:41:00Z",
    updated_at: "2026-12-06T09:41:02Z",
    sent_at: "2026-12-06T09:41:02Z",
    ...overrides,
  };
}

const rows: AccountEmailMessage[] = [
  email({}),
  email({
    id: "eml_01jf8k2m4q0000000000000002",
    kind: "password_reset",
    to: "ada@example.com",
    account_id: "acc_01jf8k2m4q0000000000000001",
    invitation_id: null,
    status: "failed",
    error: "Not sent: the link was replaced, used or revoked.",
    attempts: 0,
    sent_at: null,
  }),
];

function section(page: Page) {
  return page.getByRole("region", { name: "Recent account emails" });
}

test.describe("instance settings, recent account emails", () => {
  test("says when there are none", async ({ page }) => {
    await page.goto(settings);
    await hydrated(page);
    await expect(
      section(page).getByText("No account emails yet."),
    ).toBeVisible();
  });

  test("lists each email with its kind and status in words and a failed row's error under it", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/account_messages", {
      status: 200,
      body: pageOf(rows),
    });
    await page.goto(settings);
    await hydrated(page);
    const table = section(page).getByRole("table");
    await expect(table.getByRole("columnheader")).toHaveText([
      "Time",
      "Kind",
      "To",
      "Status",
      "Attempts",
    ]);
    const invite = table.getByRole("row", { name: /grace@example\.com/ });
    await expect(invite).toContainText("Invitation");
    await expect(invite).toContainText("Sent");
    const reset = table.getByRole("row", { name: /ada@example\.com/ });
    await expect(reset).toContainText("Password reset");
    await expect(reset).toContainText("Failed");
    await expect(
      table.getByText("Not sent: the link was replaced, used or revoked."),
    ).toBeVisible();
  });

  test("Load more asks for the next page", async ({ page, api }) => {
    api.set(
      "GET /v1/email/account_messages",
      { status: 200, body: pageOf([rows[0]], "next") },
      { status: 200, body: pageOf([rows[1]]) },
    );
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Load more" }).click();
    await expect(section(page).getByText("ada@example.com")).toBeVisible();
    expect(api.sent("GET /v1/email/account_messages")[1].search).toContain(
      "cursor=next",
    );
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds no violations with rows in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/email/account_messages", {
        status: 200,
        body: pageOf(rows),
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(settings);
      await hydrated(page);
      await expect(section(page).getByRole("table")).toBeVisible();
      const results = await new AxeBuilder({ page })
        .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
        .analyze();
      expect(results.violations).toEqual([]);
    });
  }
});
