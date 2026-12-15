import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { Approval } from "@orvano/management";

import {
  expect,
  type ApiMock,
  page as apiPage,
  problem,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const approvalsPath = projectPath("/project/ai/approvals/");
const minute = 60_000;

function approval(extra: Partial<Approval> = {}): Approval {
  const now = Date.now();
  return {
    id: "apr_01jf8k2m4q0000000000000001",
    project_id: "prj_01jf8k2m4q0000000000000000",
    kind: "migration",
    target_id: "mig_01jf8k2m4q0000000000000001",
    status: "pending",
    title: "Drop column legacy_slug from recipes",
    reason: "Slugs are generated IDs now, so the old column is unused.",
    preview: {
      lines: ['ALTER TABLE "recipes" DROP COLUMN "legacy_slug";'],
      destructive: true,
      changes_rules: false,
      affects: ["recipes.legacy_slug"],
      warnings: [],
    },
    agent: {
      id: "agt_01jf8k2m4q0000000000000001",
      name: "Claude Code",
      status: "live",
    },
    issued_by: {
      id: "acc_01jf8k2m4q0000000000000001",
      name: "Alex Kim",
      email: "alex@acme.dev",
    },
    via: "mcp",
    created_at: new Date(now - 3 * minute).toISOString(),
    expires_at: new Date(now + 23 * 60 * minute).toISOString(),
    decided_at: null,
    decided_by: null,
    note: null,
    void_reason: null,
    ...extra,
  } as Approval;
}

const rules = approval({
  id: "apr_01jf8k2m4q0000000000000002",
  title: "Change permission rules of notes",
  reason: null,
  preview: {
    lines: ['CREATE POLICY "orvano_read" ON "notes" ...'],
    destructive: false,
    changes_rules: true,
    affects: ["notes"],
    warnings: ["Anyone can read notes."],
  },
  agent: {
    id: "agt_01jf8k2m4q0000000000000002",
    name: "Cursor",
    status: "revoked",
  },
  via: "api",
});

const decided = approval({
  id: "apr_01jf8k2m4q0000000000000003",
  status: "approved",
  title: "Drop table drafts",
  decided_at: new Date(Date.now() - 10 * minute).toISOString(),
  decided_by: { id: "acc_01jf8k2m4q0000000000000001", name: "Alex Kim" },
});

const rejected = approval({
  id: "apr_01jf8k2m4q0000000000000004",
  status: "rejected",
  title: "Drop column notes.body",
  note: "Keep it for now.",
  decided_at: new Date(Date.now() - 20 * minute).toISOString(),
  decided_by: { id: "acc_01jf8k2m4q0000000000000001", name: "Alex Kim" },
});

function ok(body: unknown, status = 200) {
  return { status, body };
}

function answerLists(
  api: ApiMock,
  pending: Approval[],
  done: Approval[] = [decided, rejected],
) {
  api.set("GET /v1/approvals?status=pending&limit=50", ok(apiPage(pending)));
  api.set("GET /v1/approvals?status=decided&limit=20", ok(apiPage(done)));
  api.set("GET /v1/approvals/count", ok({ pending: pending.length }));
}

function asRole(api: ApiMock, role: "viewer" | "developer") {
  api.set("GET /v1/account/session", ok({ ...signedIn, role }));
}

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

function card(page: Page, title: string) {
  return page.getByRole("article", { name: title });
}

test.describe("approvals page (spec 0061, AC-18)", () => {
  test("shows each pending approval as the mockup draws it, then recent decisions", async ({
    page,
    api,
  }) => {
    answerLists(api, [approval(), rules]);
    await page.goto(approvalsPath);
    await hydrated(page);

    await expect(page).toHaveTitle("Approvals · Orvano");
    // Spec 0080, AC-8: the AI area's header, the strip with Approvals current, and the tab's own h2.
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("AI");
    await expect(
      page
        .getByRole("navigation", { name: "AI pages" })
        .getByRole("link", { name: "Approvals" }),
    ).toHaveAttribute("aria-current", "page");
    await expect(
      page.getByRole("heading", { level: 2, name: "Pending approvals" }),
    ).toBeVisible();

    const drop = card(page, "Drop column legacy_slug from recipes");
    await expect(drop.getByText("Pending approval")).toBeVisible();
    await expect(drop.getByText("Claude Code · alex@acme.dev")).toBeVisible();
    await expect(drop.getByText("via MCP")).toBeVisible();
    await expect(drop.locator("time").first()).toHaveText("3 minutes ago");
    await expect(drop.locator("time").first()).toHaveAttribute(
      "datetime",
      /\d/,
    );
    await expect(drop.getByText("Reason given by the agent")).toBeVisible();
    await expect(
      drop.getByText(
        "Slugs are generated IDs now, so the old column is unused.",
      ),
    ).toBeVisible();
    await expect(drop.getByLabel("What it runs")).toHaveText(
      'ALTER TABLE "recipes" DROP COLUMN "legacy_slug";',
    );
    await expect(drop.getByText("Destructive", { exact: true })).toBeVisible();
    await expect(
      drop.getByText(
        "Data in recipes.legacy_slug cannot be recovered except from a backup.",
      ),
    ).toBeVisible();
    await expect(drop.getByText(/Expires in 23 hours/)).toBeVisible();
    await expect(drop.getByRole("button", { name: "Reject" })).toBeVisible();
    await expect(
      drop.getByRole("button", { name: "Approve change" }),
    ).toBeVisible();

    // A rules change, from an agent whose token has ended: no Approve.
    const notes = card(page, "Change permission rules of notes");
    await expect(notes.getByText("via API")).toBeVisible();
    await expect(
      notes.getByText("Changes rules", { exact: true }),
    ).toBeVisible();
    await expect(
      notes.getByText(
        "This agent's token has ended, so this change can no longer run. Reject it.",
      ),
    ).toBeVisible();
    await expect(
      notes.getByRole("button", { name: "Approve change" }),
    ).toHaveCount(0);
    await expect(notes.getByRole("button", { name: "Reject" })).toBeVisible();

    const table = page
      .getByRole("region", { name: "Recent decisions" })
      .first();
    await expect(
      table.getByRole("columnheader").allTextContents(),
    ).resolves.toEqual(["Change", "Agent", "Decision", "By", "When"]);
    const first = table.getByRole("row").nth(1);
    await expect(first).toContainText("Drop table drafts");
    await expect(first).toContainText("Approved");
    await expect(first).toContainText("Alex Kim");
    await expect(first).toContainText("10 minutes ago");
    await expect(table.getByRole("row").nth(2)).toContainText(
      "Note: Keep it for now.",
    );
    await expect(table.getByRole("row").nth(2)).toContainText("Rejected");
  });

  test("approve asks first, naming what it drops, then runs and refreshes", async ({
    page,
    api,
  }) => {
    const one = approval();
    answerLists(api, [one]);
    api.set(
      `POST /v1/approvals/${one.id}/approve`,
      ok({ ...one, status: "approved" }),
    );
    await page.goto(approvalsPath);
    await hydrated(page);

    const drop = card(page, one.title);
    await drop.getByRole("button", { name: "Approve change" }).click();
    const dialog = page.getByRole("dialog", { name: "Apply this change now?" });
    await expect(dialog).toContainText(
      "It runs as you and cannot be undone. It drops: recipes.legacy_slug.",
    );
    // Cancel changes nothing and gives focus back.
    await dialog.getByRole("button", { name: "Cancel" }).click();
    await expect(dialog).toHaveCount(0);
    await expect(
      drop.getByRole("button", { name: "Approve change" }),
    ).toBeFocused();
    expect(api.sent(`POST /v1/approvals/${one.id}/approve`)).toHaveLength(0);

    answerLists(api, []);
    await drop.getByRole("button", { name: "Approve change" }).click();
    await page
      .getByRole("dialog", { name: "Apply this change now?" })
      .getByRole("button", { name: "Approve and apply" })
      .click();

    await expect
      .poll(() => api.sent(`POST /v1/approvals/${one.id}/approve`).length)
      .toBe(1);
    const sent = api.sent(`POST /v1/approvals/${one.id}/approve`)[0]!;
    expect(sent.headers["orvano-project"]).toBe(one.project_id);
    expect(sent.headers["orvano-csrf"]).toBeTruthy();
    await expect(page.getByText("Nothing waits for approval")).toBeVisible();
    await expect(
      page.getByRole("status").filter({ hasText: "Approved." }),
    ).toHaveText(`Approved. ${one.title} ran.`);
    // The card is gone, so focus goes to the tab's heading (an h2 under the AI header since spec 0080).
    await expect(
      page.getByRole("heading", { level: 2, name: "Pending approvals" }),
    ).toBeFocused();
  });

  test("a delete kind shows its preview as plain lines and approves like a migration (spec 0067)", async ({
    page,
    api,
  }) => {
    const bucket = approval({
      id: "apr_01jf8k2m4q0000000000000005",
      kind: "bucket_delete",
      target_id: "bkt_01jf8k2m4q0000000000000001",
      title: "Delete bucket photos",
      reason: "Old test data.",
      preview: {
        lines: [
          "Delete bucket photos (bkt_01jf8k2m4q0000000000000001)",
          "Its 2 files (3 kB) are removed for good.",
        ],
        destructive: true,
        changes_rules: false,
        affects: ["bucket photos"],
        warnings: ["Links to its files stop working."],
      },
    });
    answerLists(api, [bucket]);
    api.set(
      `POST /v1/approvals/${bucket.id}/approve`,
      ok({ ...bucket, status: "approved" }),
    );
    await page.goto(approvalsPath);
    await hydrated(page);

    const shown = card(page, bucket.title);
    const runs = shown.getByRole("list", { name: "What it runs" });
    await expect(runs.getByRole("listitem")).toHaveText(bucket.preview.lines);
    await expect(shown.locator("pre")).toHaveCount(0);
    await axe(page);

    answerLists(api, []);
    await shown.getByRole("button", { name: "Approve change" }).click();
    const dialog = page.getByRole("dialog", { name: "Apply this change now?" });
    await expect(dialog).toContainText("bucket photos");
    await dialog.getByRole("button", { name: "Approve and apply" }).click();
    await expect
      .poll(() => api.sent(`POST /v1/approvals/${bucket.id}/approve`).length)
      .toBe(1);
    await expect(
      page.getByRole("status").filter({ hasText: "Approved." }),
    ).toHaveText(`Approved. ${bucket.title} ran.`);
  });

  test("a site delete is named Delete site and approves like the other deletes (spec 0090, AC-17)", async ({
    page,
    api,
  }) => {
    const siteDelete = approval({
      id: "apr_01jf8k2m4q0000000000000007",
      kind: "site_delete",
      target_id: "sit_01jf8k2m4q0000000000000001",
      title: "Delete site web",
      reason: "Replaced by the new app.",
      preview: {
        lines: [
          "Delete site web (sit_01jf8k2m4q0000000000000001)",
          "Its deployments and files are removed for good.",
        ],
        destructive: true,
        changes_rules: false,
        affects: ["site web"],
        warnings: [
          "It is live: https://web.sites.example.test will answer 404",
          "1 custom domains are detached",
        ],
      },
    });
    answerLists(api, [siteDelete]);
    api.set(
      `POST /v1/approvals/${siteDelete.id}/approve`,
      ok({ ...siteDelete, status: "approved" }),
    );
    await page.goto(approvalsPath);
    await hydrated(page);

    const shown = card(page, siteDelete.title);
    await expect(
      shown.getByRole("list", { name: "What it runs" }).getByRole("listitem"),
    ).toHaveText(siteDelete.preview.lines);
    await expect(shown).toContainText("will answer 404");

    answerLists(api, []);
    await shown.getByRole("button", { name: "Approve change" }).click();
    const dialog = page.getByRole("dialog", { name: "Apply this change now?" });
    await dialog.getByRole("button", { name: "Approve and apply" }).click();
    await expect
      .poll(
        () => api.sent(`POST /v1/approvals/${siteDelete.id}/approve`).length,
      )
      .toBe(1);
    await expect(
      page.getByRole("status").filter({ hasText: "Approved." }),
    ).toHaveText(`Approved. ${siteDelete.title} ran.`);
  });

  test("reject sends the note the person writes, and checks it first", async ({
    page,
    api,
  }) => {
    const one = approval();
    answerLists(api, [one]);
    api.set(
      `POST /v1/approvals/${one.id}/reject`,
      ok({ ...one, status: "rejected", note: "Keep it." }),
    );
    await page.goto(approvalsPath);
    await hydrated(page);

    await card(page, one.title).getByRole("button", { name: "Reject" }).click();
    const dialog = page.getByRole("dialog", { name: "Reject this change?" });
    const note = dialog.getByLabel("Note for the agent (optional)");
    await note.fill("x".repeat(501));
    await dialog.getByRole("button", { name: "Reject" }).click();
    await expect(
      dialog.getByText("Keep the note to 500 characters or fewer."),
    ).toBeVisible();
    await expect(note).toBeFocused();
    await expect(note).toHaveAttribute("aria-invalid", "true");
    expect(api.sent(`POST /v1/approvals/${one.id}/reject`)).toHaveLength(0);

    await note.fill("  Keep it.  ");
    await dialog.getByRole("button", { name: "Reject" }).click();
    await expect
      .poll(() => api.sent(`POST /v1/approvals/${one.id}/reject`).length)
      .toBe(1);
    expect(api.sent(`POST /v1/approvals/${one.id}/reject`)[0]!.body).toEqual({
      note: "Keep it.",
    });
  });

  test("a 409 from approve shows its detail in the card and reads the lists again", async ({
    page,
    api,
  }) => {
    const one = approval();
    answerLists(api, [one]);
    api.set(
      `POST /v1/approvals/${one.id}/approve`,
      problem(
        409,
        "approval.in_progress",
        "Someone is deciding this approval right now.",
        {
          hint: "Someone is deciding it right now. Wait a few seconds and refresh.",
        },
      ),
    );
    await page.goto(approvalsPath);
    await hydrated(page);
    const before = api.sent("GET /v1/approvals").length;

    const drop = card(page, one.title);
    await drop.getByRole("button", { name: "Approve change" }).click();
    await page
      .getByRole("dialog", { name: "Apply this change now?" })
      .getByRole("button", { name: "Approve and apply" })
      .click();

    await expect(drop.getByRole("alert")).toContainText(
      "Someone is deciding this approval right now.",
    );
    await expect(drop.getByRole("alert")).toContainText(
      "Wait a few seconds and refresh.",
    );
    await expect
      .poll(() => api.sent("GET /v1/approvals").length)
      .toBeGreaterThan(before);
    await expect(
      drop.getByRole("button", { name: "Approve change" }),
    ).toBeFocused();
  });

  test("a stale approval's 409 stays on the page after its card leaves the list", async ({
    page,
    api,
  }) => {
    const one = approval();
    answerLists(api, [one]);
    api.set(
      `POST /v1/approvals/${one.id}/approve`,
      problem(
        409,
        "approval.stale",
        "This approval was voided (plan_applied) and nothing ran.",
        { hint: "The agent can plan and ask again." },
      ),
    );
    await page.goto(approvalsPath);
    await hydrated(page);

    answerLists(
      api,
      [],
      [{ ...one, status: "voided", void_reason: "plan_applied" }],
    );
    await card(page, one.title)
      .getByRole("button", { name: "Approve change" })
      .click();
    await page
      .getByRole("dialog", { name: "Apply this change now?" })
      .getByRole("button", { name: "Approve and apply" })
      .click();

    await expect(page.getByRole("alert").first()).toContainText(
      `${one.title}: This approval was voided (plan_applied) and nothing ran.`,
    );
    await expect(
      page.getByRole("region", { name: "Recent decisions" }).first(),
    ).toContainText("Voided");
  });

  test("a viewer sees every approval but neither button", async ({
    page,
    api,
  }) => {
    asRole(api, "viewer");
    answerLists(api, [approval()]);
    await page.goto(approvalsPath);
    await hydrated(page);

    await expect(card(page, approval().title)).toBeVisible();
    await expect(
      page.getByText(
        "Developers and admins can approve or reject these changes.",
      ),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "Reject" })).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: "Approve change" }),
    ).toHaveCount(0);
  });

  test("empty, failed and no decisions states", async ({ page, api }) => {
    answerLists(api, [], []);
    await page.goto(approvalsPath);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Nothing waits for approval" }),
    ).toBeVisible();
    await expect(page.getByText("No decisions yet.")).toBeVisible();

    api.set(
      "GET /v1/approvals?status=pending&limit=50",
      problem(503, "internal.unavailable", "Orvano is busy.", {
        hint: "Try again.",
      }),
    );
    await page.reload();
    await hydrated(page);
    await expect(
      page.getByRole("alert").filter({ hasText: "Orvano is busy." }),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "Try again" })).toBeVisible();
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`passes axe in ${colorScheme}, with cards, a dialog and the table`, async ({
      page,
      api,
    }) => {
      answerLists(api, [approval(), rules]);
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(approvalsPath);
      await hydrated(page);
      await expect(card(page, approval().title)).toBeVisible();
      await expect(
        page
          .getByRole("region", { name: "Recent decisions" })
          .getByRole("table"),
      ).toBeVisible();
      await axe(page);

      await card(page, approval().title)
        .getByRole("button", { name: "Reject" })
        .click();
      await expect(page.getByRole("dialog")).toBeVisible();
      await axe(page);
    });
  }
});

test.describe("approvals badge and sidebar item (spec 0061, AC-19)", () => {
  test("the top bar links the pending count to the page, and hides at zero", async ({
    page,
    api,
  }) => {
    answerLists(api, [approval(), rules]);
    await page.goto(projectPath("/project/webhooks/"));
    await hydrated(page);

    const badge = page
      .getByRole("banner")
      .getByRole("link", { name: "2 pending approvals" });
    await expect(badge).toBeVisible();
    // The expanded sidebar names the count on its AI item too (spec 0074, AC-18; labelled AI by spec 0080).
    await expect(
      page
        .getByRole("navigation", { name: "Project" })
        .getByRole("link", { name: /^AI\W+2 pending approvals$/ }),
    ).toBeVisible();
    await badge.click();
    await expect(page).toHaveURL(
      /\/console\/project\/ai\/approvals\/\?project=prj_/,
    );
    await expect(
      page.getByRole("heading", { level: 2, name: "Pending approvals" }),
    ).toBeVisible();

    api.set("GET /v1/approvals/count", ok({ pending: 1 }));
    await page.reload();
    await hydrated(page);
    await expect(
      page
        .getByRole("banner")
        .getByRole("link", { name: "1 pending approval", exact: true }),
    ).toBeVisible();

    api.set("GET /v1/approvals/count", ok({ pending: 0 }));
    await page.reload();
    await hydrated(page);
    await expect(
      page.getByRole("heading", { level: 2, name: "Pending approvals" }),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: /pending approval/ }),
    ).toHaveCount(0);
  });

  test("outside a project there is no badge, and the AI item opens the Agents tab", async ({
    page,
    api,
  }) => {
    answerLists(api, [approval()]);
    await page.goto("./");
    await hydrated(page);
    await expect(
      page.getByRole("link", { name: /pending approval/ }),
    ).toHaveCount(0);
    expect(api.sent("GET /v1/approvals/count")).toHaveLength(0);

    await page.goto(projectPath("/project/webhooks/"));
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Project" })
      .getByRole("link", { name: /^AI/ })
      .click();
    await expect(page).toHaveURL(/\/console\/project\/ai\/\?project=prj_/);
  });
});
