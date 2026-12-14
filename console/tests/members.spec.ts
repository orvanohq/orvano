import AxeBuilder from "@axe-core/playwright";

import type { Invitation, InvitationCreated } from "@orvano/management";

import {
  adminMember,
  expect,
  page as listPage,
  problem,
  savedSmtpSettings,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, path } from "./helpers";

const grace = {
  ...adminMember,
  id: "mem_01jf8k2m4q0000000000000001",
  account_id: "acc_01jf8k2m4q0000000000000001",
  email: "grace@example.com",
  name: "Grace Hopper",
  role: "viewer" as const,
  last_seen_at: null,
};

const pendingInvite: Invitation = {
  id: "inv_01jf8k2m4q0000000000000000",
  email: "linus@example.com",
  role: "developer",
  invited_by: { account_id: signedIn.account.id, name: "Ada Lovelace" },
  created_at: "2026-12-01T10:00:00.000000Z",
  updated_at: "2026-12-01T10:00:00.000000Z",
  expires_at: "2026-12-08T10:00:00.000000Z",
  expired: false,
  email_delivery: null,
};

const expiredInvite: Invitation = {
  ...pendingInvite,
  id: "inv_01jf8k2m4q0000000000000001",
  email: "old@example.com",
  invited_by: null,
  expired: true,
};

function created(body: Partial<InvitationCreated> = {}): InvitationCreated {
  return {
    ...pendingInvite,
    token: "tok_abcdefghijklmnopqrstuvwxyz0123456789ABCDE",
    accept_url:
      "https://orvano.example.com/console/invite/#tok_abcdefghijklmnopqrstuvwxyz0123456789ABCDE",
    replaced: false,
    email_skipped: "smtp_not_configured",
    ...body,
  };
}

test.describe("members page as an admin", () => {
  test.beforeEach(({ api }) => {
    api.set("GET /v1/members", {
      status: 200,
      body: listPage([adminMember, grace]),
    });
    api.set("GET /v1/invitations", {
      status: 200,
      body: listPage([pendingInvite, expiredInvite]),
    });
  });

  test("lists every member with the role, the join date and the last activity", async ({
    page,
  }) => {
    await page.goto(path("/members/"));
    await hydrated(page);

    const table = page.getByRole("table", { name: "Members of this instance" });
    const ada = table.getByRole("row", { name: /Ada Lovelace/ });
    await expect(ada.getByText("You")).toBeVisible();
    await expect(
      ada.getByRole("combobox", { name: "Role of Ada Lovelace" }),
    ).toHaveText("Admin");
    await expect(ada.getByText(/^Dec 1, /).first()).toBeVisible();
    const viewer = table.getByRole("row", { name: /Grace Hopper/ });
    await expect(viewer.getByText("Never")).toBeVisible();
    await expect(viewer.getByText("You")).toHaveCount(0);
  });

  test("invites with an email and a role and shows the link once", async ({
    page,
    api,
    context,
  }) => {
    await context.grantPermissions(["clipboard-read", "clipboard-write"]);
    api.set("POST /v1/invitations", {
      status: 201,
      body: created({ replaced: true }),
    });
    await page.goto(path("/members/"));
    await hydrated(page);

    await page.getByRole("button", { name: "Invite member" }).click();
    const dialog = page.getByRole("dialog", { name: "Invite member" });
    await expect(dialog.getByRole("combobox", { name: "Role" })).toHaveText(
      "Developer",
    );
    await dialog.getByLabel("Email", { exact: true }).fill("not-an-email");
    await dialog.getByRole("button", { name: "Create link" }).click();
    await expect(dialog.getByText("Enter an email with one @")).toBeVisible();

    await dialog.getByLabel("Email", { exact: true }).fill("linus@example.com");
    await dialog.getByRole("combobox", { name: "Role" }).click();
    await page.getByRole("option", { name: "Admin" }).click();
    await expect(
      dialog.getByText("Everything, including members"),
    ).toBeVisible();
    await dialog.getByRole("button", { name: "Create link" }).click();

    const share = page.getByRole("dialog", { name: "Share the invite link" });
    await expect(
      share.getByLabel("Invite link for linus@example.com"),
    ).toHaveValue(/\/console\/invite\/#tok_/);
    await expect(share.getByText("This link is shown once.")).toBeVisible();
    await expect(
      share.getByText("The earlier link for this email no longer works."),
    ).toBeVisible();
    await expect(
      share.getByText("Email isn't set up, so share the link yourself."),
    ).toBeVisible();
    await share.getByRole("button", { name: "Copy link" }).click();
    await expect(share.getByRole("status")).toHaveText("Copied");
    expect(api.sent("POST /v1/invitations")[0].body).toEqual({
      email: "linus@example.com",
      role: "admin",
      send_email: false,
    });
  });

  test("without SMTP the email box is off and points to Instance settings", async ({
    page,
  }) => {
    await page.goto(path("/members/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Invite member" }).click();
    const dialog = page.getByRole("dialog", { name: "Invite member" });
    const box = dialog.getByRole("checkbox", {
      name: "Email the link to them",
    });
    await expect(box).toBeDisabled();
    await expect(box).not.toBeChecked();
    await expect(
      dialog.getByText("Email isn't set up on this instance."),
    ).toBeVisible();
    await expect(
      dialog.getByRole("link", { name: "Set it up in Instance settings" }),
    ).toHaveAttribute("href", "/console/settings/");
  });

  test("with SMTP the link is emailed by default and the dialog says so", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: savedSmtpSettings });
    api.set("POST /v1/invitations", {
      status: 201,
      body: created({
        email_delivery: {
          id: "eml_01jf8k2m4q0000000000000000",
          status: "queued",
          error: null,
          sent_at: null,
        },
        email_skipped: null,
      }),
    });
    await page.goto(path("/members/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Invite member" }).click();
    const dialog = page.getByRole("dialog", { name: "Invite member" });
    await expect(
      dialog.getByRole("checkbox", { name: "Email the link to them" }),
    ).toBeChecked();
    await dialog.getByLabel("Email", { exact: true }).fill("linus@example.com");
    await dialog.getByRole("button", { name: "Create link" }).click();

    const share = page.getByRole("dialog", { name: "Share the invite link" });
    await expect(
      share.getByText("We emailed this link to linus@example.com."),
    ).toBeVisible();
    await expect(
      share.getByLabel("Invite link for linus@example.com"),
    ).toHaveValue(/^https:\/\/orvano\.example\.com\/console\/invite\/#tok_/);
    expect(api.sent("POST /v1/invitations")[0].body).toEqual({
      email: "linus@example.com",
      role: "developer",
      send_email: true,
    });
  });

  test("with SMTP the admin can choose not to email the link", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: savedSmtpSettings });
    api.set("POST /v1/invitations", {
      status: 201,
      body: created({ email_skipped: "not_requested" }),
    });
    await page.goto(path("/members/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Invite member" }).click();
    const dialog = page.getByRole("dialog", { name: "Invite member" });
    await dialog.getByLabel("Email", { exact: true }).fill("linus@example.com");
    await dialog
      .getByRole("checkbox", { name: "Email the link to them" })
      .click();
    await dialog.getByRole("button", { name: "Create link" }).click();

    const share = page.getByRole("dialog", { name: "Share the invite link" });
    await expect(
      share.getByLabel("Invite link for linus@example.com"),
    ).toBeVisible();
    await expect(share.getByText("We emailed this link")).toHaveCount(0);
    await expect(share.getByText("Email isn't set up")).toHaveCount(0);
    expect(api.sent("POST /v1/invitations")[0].body).toEqual({
      email: "linus@example.com",
      role: "developer",
      send_email: false,
    });
  });

  test("a failed SMTP read leaves the box on and lets the server decide", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/smtp", {
      status: 503,
      body: problem(503, "internal.unavailable", "Try again later."),
    });
    await page.goto(path("/members/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Invite member" }).click();
    const box = page
      .getByRole("dialog", { name: "Invite member" })
      .getByRole("checkbox", { name: "Email the link to them" });
    await expect(box).toBeEnabled();
    await expect(box).toBeChecked();
  });

  test("Escape while the link is being made keeps the dialog, so the one time link is not lost", async ({
    page,
  }) => {
    // Review 2026-12-01, minor: a slow invite answer, and the person presses Escape and clicks outside meanwhile.
    let release: () => void = () => {};
    const answered = new Promise<void>((resolve) => (release = resolve));
    await page.route("**/v1/invitations", async (route) => {
      if (route.request().method() !== "POST") {
        await route.fallback();
        return;
      }
      await answered;
      await route.fulfill({
        status: 201,
        contentType: "application/json",
        body: JSON.stringify(created()),
      });
    });
    await page.emulateMedia({ reducedMotion: "reduce" });
    await page.goto(path("/members/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Invite member" }).click();
    const dialog = page.getByRole("dialog", { name: "Invite member" });
    await dialog.getByLabel("Email", { exact: true }).fill("linus@example.com");
    await dialog.getByRole("button", { name: "Create link" }).click();
    await expect(
      dialog.getByRole("button", { name: "Create link" }),
    ).toBeDisabled();

    await page.keyboard.press("Escape");
    await page.mouse.click(5, 5);
    // Let a close (and its exit animation) finish before looking, so a closed dialog cannot pass as open.
    await page.waitForTimeout(400);
    await expect(dialog).toBeVisible();

    release();
    await expect(
      page.getByRole("dialog", { name: "Share the invite link" }),
    ).toBeVisible();
  });

  test("an email that has an account shows the problem in the dialog", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/invitations",
      problem(
        409,
        "invitation.email_taken",
        "An account with this email exists already.",
        {
          hint: "They can sign in. If they were just removed, try again in a minute.",
        },
      ),
    );
    await page.goto(path("/members/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Invite member" }).click();
    const dialog = page.getByRole("dialog", { name: "Invite member" });
    await dialog.getByLabel("Email", { exact: true }).fill("grace@example.com");
    await dialog.getByRole("button", { name: "Create link" }).click();
    await expect(
      dialog.getByRole("alert").filter({ hasText: "Already a member" }),
    ).toBeVisible();
  });

  test("changes another member's role at once", async ({ page, api }) => {
    api.set("PATCH /v1/members/mem_01jf8k2m4q0000000000000001", {
      status: 200,
      body: { ...grace, role: "developer" },
    });
    await page.goto(path("/members/"));
    await hydrated(page);

    await page.getByRole("combobox", { name: "Role of Grace Hopper" }).click();
    await page.getByRole("option", { name: "Developer" }).click();

    await expect
      .poll(
        () =>
          api.sent("PATCH /v1/members/mem_01jf8k2m4q0000000000000001").length,
      )
      .toBe(1);
    expect(
      api.sent("PATCH /v1/members/mem_01jf8k2m4q0000000000000001")[0].body,
    ).toEqual({ role: "developer" });
    await expect(page.getByRole("dialog")).toHaveCount(0);
  });

  test("changing your own role asks first, and the last admin problem keeps the role", async ({
    page,
    api,
  }) => {
    api.set(
      "PATCH /v1/members/mem_01jf8k2m4q0000000000000000",
      problem(
        409,
        "member.last_admin",
        "This member is the organization's only admin.",
        {
          hint: "Make someone else an admin first.",
        },
      ),
    );
    await page.goto(path("/members/"));
    await hydrated(page);

    await page.getByRole("combobox", { name: "Role of Ada Lovelace" }).click();
    await page.getByRole("option", { name: "Viewer" }).click();
    const confirm = page.getByRole("dialog", { name: "Change your own role?" });
    await expect(
      confirm.getByText("You will lose access to members"),
    ).toBeVisible();
    await confirm.getByRole("button", { name: "Change my role" }).click();

    await expect(
      page.getByRole("alert").filter({ hasText: "only admin" }),
    ).toContainText("Make someone else an admin first.");
    await expect(
      page.getByRole("combobox", { name: "Role of Ada Lovelace" }),
    ).toHaveText("Admin");
  });

  test("removes a member after a confirm naming them", async ({
    page,
    api,
  }) => {
    api.set("DELETE /v1/members/mem_01jf8k2m4q0000000000000001", {
      status: 204,
    });
    await page.goto(path("/members/"));
    await hydrated(page);

    await page.getByRole("button", { name: "Remove Grace Hopper" }).click();
    const confirm = page.getByRole("dialog", { name: "Remove Grace Hopper?" });
    await expect(confirm.getByText("their account is deleted")).toBeVisible();
    await confirm.getByRole("button", { name: "Remove" }).click();
    await expect
      .poll(
        () =>
          api.sent("DELETE /v1/members/mem_01jf8k2m4q0000000000000001").length,
      )
      .toBe(1);
  });

  test("lists pending invitations with copy new link and revoke", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/invitations", {
      status: 201,
      body: created({ replaced: true }),
    });
    api.set("DELETE /v1/invitations/inv_01jf8k2m4q0000000000000000", {
      status: 204,
    });
    await page.goto(path("/members/"));
    await hydrated(page);

    const section = page.getByRole("region", { name: "Pending invitations" });
    await expect(
      section.getByRole("row", { name: /linus@example.com/ }),
    ).toContainText("Ada Lovelace");
    const old = section.getByRole("row", { name: /old@example.com/ });
    await expect(old).toContainText("Expired");
    await expect(old).toContainText("A removed member");

    await expect(
      section.getByRole("row", { name: /linus@example.com/ }),
    ).toContainText("Not emailed");

    await section
      .getByRole("button", { name: "Copy new link for linus@example.com" })
      .click();
    const confirm = page.getByRole("dialog", {
      name: "Make a new link for linus@example.com?",
    });
    await expect(confirm).toContainText("The current link stops working.");
    await expect(
      confirm.getByRole("checkbox", { name: "Email the link to them" }),
    ).toBeDisabled();
    expect(api.sent("POST /v1/invitations")).toHaveLength(0);
    await confirm.getByRole("button", { name: "Make new link" }).click();
    await expect(
      page.getByRole("dialog", { name: "Share the invite link" }),
    ).toBeVisible();
    expect(api.sent("POST /v1/invitations")[0].body).toEqual({
      email: "linus@example.com",
      role: "developer",
      send_email: false,
    });
    await page.getByRole("button", { name: "Done" }).click();

    await section
      .getByRole("button", {
        name: "Revoke the invitation for linus@example.com",
      })
      .click();
    await page
      .getByRole("dialog", {
        name: "Revoke the invitation for linus@example.com?",
      })
      .getByRole("button", { name: "Revoke" })
      .click();
    await expect
      .poll(
        () =>
          api.sent("DELETE /v1/invitations/inv_01jf8k2m4q0000000000000000")
            .length,
      )
      .toBe(1);
  });

  test("the Email column shows each invitation's email in words, with a failed one's error", async ({
    page,
    api,
  }) => {
    const email = (status: string, error: string | null = null) => ({
      id: "eml_01jf8k2m4q0000000000000000" as const,
      status,
      error,
      sent_at: status === "sent" ? "2026-12-01T10:00:05.000000Z" : null,
    });
    api.set("GET /v1/invitations", {
      status: 200,
      body: listPage([
        { ...pendingInvite, email_delivery: email("sent") },
        {
          ...pendingInvite,
          id: "inv_01jf8k2m4q0000000000000002",
          email: "sending@example.com",
          email_delivery: email("queued"),
        },
        {
          ...pendingInvite,
          id: "inv_01jf8k2m4q0000000000000003",
          email: "bounce@example.com",
          email_delivery: email("failed", "550 5.1.1 No such user"),
        },
        expiredInvite,
      ]),
    });
    await page.goto(path("/members/"));
    await hydrated(page);

    const section = page.getByRole("region", { name: "Pending invitations" });
    await expect(
      section.getByRole("columnheader", { name: "Email" }).nth(1),
    ).toBeVisible();
    await expect(
      section.getByRole("row", { name: /linus@example.com/ }),
    ).toContainText("Sent");
    await expect(
      section.getByRole("row", { name: /sending@example.com/ }),
    ).toContainText("Sending");
    const failed = section.getByRole("row", { name: /bounce@example.com/ });
    await expect(failed).toContainText("Failed");
    await expect(failed).toContainText("550 5.1.1 No such user");
    await expect(
      section.getByRole("row", { name: /old@example.com/ }),
    ).toContainText("Not emailed");
  });

  test("Copy new link with SMTP emails the new link unless the box is cleared", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/smtp", { status: 200, body: savedSmtpSettings });
    api.set("POST /v1/invitations", {
      status: 201,
      body: created({ replaced: true, email_skipped: "not_requested" }),
    });
    await page.goto(path("/members/"));
    await hydrated(page);
    await page
      .getByRole("button", { name: "Copy new link for linus@example.com" })
      .click();
    const confirm = page.getByRole("dialog", {
      name: "Make a new link for linus@example.com?",
    });
    const box = confirm.getByRole("checkbox", {
      name: "Email the link to them",
    });
    await expect(box).toBeChecked();
    await box.click();
    await confirm.getByRole("button", { name: "Make new link" }).click();
    await expect(
      page.getByRole("dialog", { name: "Share the invite link" }),
    ).toBeVisible();
    expect(api.sent("POST /v1/invitations")[0].body).toEqual({
      email: "linus@example.com",
      role: "developer",
      send_email: false,
    });
  });

  test("an empty invitations list says so", async ({ page, api }) => {
    api.set("GET /v1/invitations", { status: 200, body: listPage([]) });
    await page.goto(path("/members/"));
    await hydrated(page);
    await expect(page.getByText("No pending invitations")).toBeVisible();
  });

  test("loads the next page on Load more", async ({ page, api }) => {
    api.set("GET /v1/members", {
      status: 200,
      body: listPage([adminMember], "next-cursor"),
    });
    await page.goto(path("/members/"));
    await hydrated(page);
    api.set("GET /v1/members", { status: 200, body: listPage([grace]) });

    await page
      .getByRole("table", { name: "Members of this instance" })
      .waitFor();
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(
      page
        .getByRole("table", { name: "Members of this instance" })
        .getByRole("row", { name: /Grace Hopper/ }),
    ).toBeVisible();
  });

  test("a failed list shows the problem and retries", async ({ page, api }) => {
    api.set(
      "GET /v1/members",
      problem(503, "service.unavailable", "The database is not ready.", {
        hint: "Try again in a few seconds.",
      }),
      { status: 200, body: listPage([adminMember]) },
    );
    await page.goto(path("/members/"));
    await hydrated(page);

    const alert = page.getByRole("alert").filter({ hasText: "not ready" });
    await expect(alert).toContainText("Try again in a few seconds.");
    await alert.getByRole("button", { name: "Try again" }).click();
    await expect(
      page
        .getByRole("table", { name: "Members of this instance" })
        .getByRole("row", { name: /Ada Lovelace/ }),
    ).toBeVisible();
  });

  test("the invite flow works by keyboard alone", async ({ page, api }) => {
    api.set("POST /v1/invitations", { status: 201, body: created() });
    await page.goto(path("/members/"));
    await hydrated(page);

    await page.getByRole("button", { name: "Invite member" }).focus();
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Invite member" });
    await expect(dialog.getByLabel("Email", { exact: true })).toBeFocused();
    await page.keyboard.type("linus@example.com");
    await page.keyboard.press("Enter");
    await expect(
      page.getByRole("dialog", { name: "Share the invite link" }),
    ).toBeVisible();
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`has no axe violations, nor do its dialogs (${colorScheme})`, async ({
      page,
      api,
    }) => {
      api.set("POST /v1/invitations", { status: 201, body: created() });
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(path("/members/"));
      await hydrated(page);
      await expect(
        page.getByRole("row", { name: /linus@example.com/ }),
      ).toBeVisible();
      expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);

      await page.getByRole("button", { name: "Invite member" }).click();
      await expect(page.getByRole("dialog")).toBeVisible();
      expect(
        (await new AxeBuilder({ page }).include('[role="dialog"]').analyze())
          .violations,
      ).toEqual([]);
      await page
        .getByRole("dialog")
        .getByLabel("Email", { exact: true })
        .fill("linus@example.com");
      await page.getByRole("button", { name: "Create link" }).click();
      await expect(
        page.getByRole("dialog", { name: "Share the invite link" }),
      ).toBeVisible();
      expect(
        (await new AxeBuilder({ page }).include('[role="dialog"]').analyze())
          .violations,
      ).toEqual([]);
      await page.getByRole("button", { name: "Done" }).click();

      await page.getByRole("button", { name: "Remove Grace Hopper" }).click();
      await expect(page.getByRole("dialog")).toBeVisible();
      expect(
        (await new AxeBuilder({ page }).include('[role="dialog"]').analyze())
          .violations,
      ).toEqual([]);
    });
  }
});

for (const role of ["developer", "viewer"] as const) {
  test.describe(`members page as a ${role}`, () => {
    test.beforeEach(({ api }) => {
      api.set("GET /v1/account/session", {
        status: 200,
        body: { ...signedIn, role },
      });
      api.set("GET /v1/members", {
        status: 200,
        body: listPage([
          { ...adminMember, role },
          { ...grace, role: "admin" },
        ]),
      });
    });

    test("shows the table read only, with no admin controls and no invitations", async ({
      page,
      api,
    }) => {
      await page.goto(path("/members/"));
      await hydrated(page);
      const table = page.getByRole("table", {
        name: "Members of this instance",
      });
      await expect(
        table.getByRole("row", { name: /Grace Hopper/ }).getByText("Admin"),
      ).toBeVisible();
      await expect(
        page.getByRole("button", { name: "Invite member" }),
      ).toHaveCount(0);
      await expect(page.getByRole("combobox")).toHaveCount(0);
      await expect(page.getByRole("button", { name: /Remove/ })).toHaveCount(0);
      await expect(
        page.getByRole("region", { name: "Pending invitations" }),
      ).toHaveCount(0);
      expect(api.sent("GET /v1/invitations")).toHaveLength(0);
    });

    test("the rail hides instance settings and the audit log", async ({
      page,
    }) => {
      await page.goto(path("/members/"));
      await hydrated(page);
      const rail = page.getByRole("navigation", { name: "Instance" });
      await expect(rail.getByRole("link", { name: "Members" })).toBeVisible();
      await expect(rail.getByRole("link")).toHaveCount(2);
      await expect(rail.getByRole("link", { name: "Audit log" })).toHaveCount(
        0,
      );
      await expect(
        rail.getByRole("link", { name: "Instance settings" }),
      ).toHaveCount(0);
    });
  });
}

test("a 403 role_required reads the session again, and the controls follow the new role", async ({
  page,
  api,
}) => {
  api.set("GET /v1/members", {
    status: 200,
    body: listPage([adminMember, grace]),
  });
  api.set("GET /v1/invitations", { status: 200, body: listPage([]) });
  api.set(
    "PATCH /v1/members/mem_01jf8k2m4q0000000000000001",
    problem(
      403,
      "auth.role_required",
      "This call needs the admin role or higher, and you are a developer.",
      {
        hint: "Ask an admin to change your role on the Members page.",
      },
    ),
  );
  await page.goto(path("/members/"));
  await hydrated(page);
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role: "developer" },
  });

  await page.getByRole("combobox", { name: "Role of Grace Hopper" }).click();
  await page.getByRole("option", { name: "Developer" }).click();

  await expect(
    page.getByRole("alert").filter({ hasText: "you are a developer" }),
  ).toContainText("Ask an admin");
  await expect(page.getByRole("button", { name: "Invite member" })).toHaveCount(
    0,
  );
  expect(api.sent("GET /v1/account/session").length).toBeGreaterThan(1);
  await expect(
    page.getByRole("alert").filter({ hasText: "Your role is now developer" }),
  ).toContainText("An admin changed it from admin");
});

test("a role drop found by a background reload says so above the page, until dismissed", async ({
  page,
  api,
}) => {
  // The real path (spec 0011, AC-16): the admin only invitations list reloads on focus, gets the 403, and the
  // section that would show it disappears with the admin controls; the notice keeps the reason on screen.
  api.set("GET /v1/members", {
    status: 200,
    body: listPage([adminMember, grace]),
  });
  api.set("GET /v1/invitations", { status: 200, body: listPage([]) });
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto(path("/members/"));
  await hydrated(page);
  await expect(
    page.getByRole("button", { name: "Invite member" }),
  ).toBeVisible();

  api.set(
    "GET /v1/invitations",
    problem(
      403,
      "auth.role_required",
      "This call needs the admin role or higher, and you are a viewer.",
    ),
  );
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role: "viewer" },
  });
  await page.evaluate(() =>
    window.dispatchEvent(new Event("visibilitychange")),
  );
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));

  const notice = page
    .getByRole("alert")
    .filter({ hasText: "Your role is now viewer" });
  await expect(notice).toBeVisible();
  await expect(page.getByRole("button", { name: "Invite member" })).toHaveCount(
    0,
  );
  await expect(
    page.getByRole("navigation", { name: "Instance" }).getByRole("link"),
  ).toHaveCount(2);
  expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);

  await notice.getByRole("button", { name: "Dismiss" }).click();
  await expect(notice).toHaveCount(0);
});

test("no notice on first load, nor when a role goes up", async ({
  page,
  api,
}) => {
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role: "viewer" },
  });
  api.set("GET /v1/members", {
    status: 200,
    body: listPage([adminMember, grace]),
  });
  await page.goto(path("/members/"));
  await hydrated(page);
  await expect(
    page.getByRole("table", { name: "Members of this instance" }),
  ).toBeVisible();
  await expect(page.getByText("Your role is now")).toHaveCount(0);
});

test("a removed account sees the no access screen with sign out", async ({
  page,
  api,
}) => {
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, organization: null, role: null, access: "none" },
  });
  api.set("DELETE /v1/account/session", { status: 204 });
  await page.goto(path("/members/"));
  await hydrated(page);

  await expect(
    page.getByRole("heading", {
      name: "You no longer have access to this instance",
    }),
  ).toBeVisible();
  await expect(page.getByText("ada@example.com")).toBeVisible();
  await expect(page.getByText("Finishing setup")).toHaveCount(0);
  expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
  api.signedOut();
  await page.getByRole("button", { name: "Sign out" }).click();
  await expect(page).toHaveURL(/\/console\/sign-in\//);
  expect(api.sent("DELETE /v1/account/session")).toHaveLength(1);
});
