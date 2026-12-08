import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { User, UserSession } from "@orvano/management";

import {
  expect,
  page as pageOf,
  problem,
  sampleUser,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, path, projectId } from "./helpers";

const userPath = (id: string = sampleUser.id) =>
  `${path("/project/auth/user/")}?project=${projectId}&user=${id}`;
const userApi = `/v1/auth/users/${sampleUser.id}`;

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

function section(page: Page, name: string) {
  return page.getByRole("region", { name, exact: true }).first();
}

const session: UserSession = {
  id: "uss_01jf8k2m4q0000000000000001",
  user_id: sampleUser.id,
  sign_in_method: "magic_link",
  ip: "203.0.113.7",
  user_agent: "Mozilla/5.0 (Macintosh) Safari/605.1.15",
  created_at: "2026-12-05T09:00:00.000000Z",
  last_refreshed_at: "2026-12-05T09:30:00.000000Z",
  idle_expires_at: "2026-12-12T09:30:00.000000Z",
  expires_at: "2027-01-04T09:00:00.000000Z",
};

test.describe("auth, one user (spec 0027, AC-18)", () => {
  test("shows the ID, email, password state, dates, identities and sessions", async ({
    page,
    api,
  }) => {
    api.set(`GET ${userApi}/sessions`, {
      status: 200,
      body: pageOf([session]),
    });
    await page.goto(userPath());
    await hydrated(page);
    const details = section(page, "Details");
    await expect(details).toContainText(sampleUser.id);
    await expect(
      details.getByRole("button", { name: "Copy user ID" }),
    ).toBeVisible();
    await expect(details).toContainText("Verified");
    await expect(details).toContainText("Set on Dec 2, 2026");
    await expect(details).toContainText("Dec 5, 2026");
    // The password was set after the email was verified: no note.
    await expect(
      section(page, "Password").getByRole("button", {
        name: "Clear password",
      }),
    ).toHaveCount(1);
    await expect(section(page, "Password")).not.toContainText(
      "may have been set",
    );

    const identities = section(page, "Google and Apple accounts");
    await expect(identities).toContainText("Grace Hopper");
    const sessions = section(page, "Sessions");
    await expect(sessions).toContainText("Magic link");
    await expect(sessions).toContainText("203.0.113.7");
    await expect(sessions).toContainText("Safari");
    expect(api.sent(`GET ${userApi}`)[0]!.headers["orvano-project"]).toBe(
      projectId,
    );
  });

  test("labels: add and remove chips, a bad one refused here, Save sends the whole set", async ({
    page,
    api,
  }) => {
    api.set(`PATCH ${userApi}`, {
      status: 200,
      body: { ...sampleUser, labels: ["beta"] },
    });
    await page.goto(userPath());
    await hydrated(page);
    const labels = section(page, "Labels");
    const save = labels.getByRole("button", { name: "Save labels" });
    await expect(save).toBeDisabled();

    await labels.getByLabel("Add a label").fill("Beta");
    await labels.getByRole("button", { name: "Add" }).click();
    await expect(labels).toContainText(
      "Use 1 to 36 lowercase letters, digits, _ or -, starting with a letter or digit.",
    );
    await labels.getByLabel("Add a label").fill("beta");
    await labels.getByLabel("Add a label").press("Enter");
    await labels.getByRole("button", { name: "Remove label pro" }).click();
    await expect(labels.getByLabel("Add a label")).toBeFocused();
    await save.click();

    await expect(labels.getByRole("status")).toHaveText("Labels saved.");
    const sent = api.sent(`PATCH ${userApi}`);
    expect(sent).toHaveLength(1);
    expect(sent[0]!.body).toEqual({ labels: ["beta"] });
    expect(sent[0]!.headers["orvano-csrf"]).toBe(signedIn.csrf_token);
    await expect(save).toBeDisabled();
  });

  test("labels: the server's refusal shows under the field", async ({
    page,
    api,
  }) => {
    api.set(
      `PATCH ${userApi}`,
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "labels",
            code: "too_many_labels",
            detail: "A user has at most 20 labels.",
          },
        ],
      }),
    );
    await page.goto(userPath());
    await hydrated(page);
    const labels = section(page, "Labels");
    await labels.getByLabel("Add a label").fill("beta");
    await labels.getByLabel("Add a label").press("Enter");
    await labels.getByRole("button", { name: "Save labels" }).click();
    await expect(labels).toContainText("A user has at most 20 labels.");
    await expect(labels.getByLabel("Add a label")).toHaveAttribute(
      "aria-invalid",
      "true",
    );
  });

  test("block asks first, sends blocked: true and gives focus back", async ({
    page,
    api,
  }) => {
    api.set(`PATCH ${userApi}`, {
      status: 200,
      body: {
        ...sampleUser,
        blocked: true,
        blocked_at: "2026-12-07T09:00:00.000000Z",
      },
    });
    await page.goto(userPath());
    await hydrated(page);
    await page.getByRole("button", { name: "Block user" }).click();
    const dialog = page.getByRole("dialog", { name: "Block this user?" });
    await expect(dialog).toBeVisible();
    await dialog.getByRole("button", { name: "Cancel" }).click();
    await expect(
      page.getByRole("button", { name: "Block user" }),
    ).toBeFocused();
    expect(api.sent(`PATCH ${userApi}`)).toHaveLength(0);

    await page.getByRole("button", { name: "Block user" }).click();
    await dialog.getByRole("button", { name: "Block user" }).click();
    await expect(dialog).toBeHidden();
    expect(api.sent(`PATCH ${userApi}`)[0]!.body).toEqual({ blocked: true });
    await expect(page.getByRole("button", { name: "Unblock" })).toBeFocused();
    await expect(page.getByRole("main")).toContainText("Blocked since");
  });

  test("delete needs the email typed, then goes back to Users", async ({
    page,
    api,
  }) => {
    api.set(`DELETE ${userApi}`, { status: 204 });
    await page.goto(userPath());
    await hydrated(page);
    await page.getByRole("button", { name: "Delete user" }).click();
    const dialog = page.getByRole("dialog", { name: "Delete this user?" });
    const confirm = dialog.getByRole("button", { name: "Delete user" });
    await expect(confirm).toBeDisabled();
    await dialog
      .getByLabel(`Type ${sampleUser.email!} to confirm`)
      .fill("grace@users.example");
    await expect(confirm).toBeDisabled();
    await dialog
      .getByLabel(`Type ${sampleUser.email!} to confirm`)
      .fill(sampleUser.email!);
    await confirm.click();
    await expect(page).toHaveURL(
      new RegExp(`/console/project/auth/\\?project=${projectId}$`),
    );
    expect(api.sent(`DELETE ${userApi}`)).toHaveLength(1);
  });

  test("a user with no email is deleted by typing the ID", async ({
    page,
    api,
  }) => {
    const noEmail: User = {
      ...sampleUser,
      email: null,
      email_verified: false,
      email_verified_at: null,
      has_password: false,
      password_changed_at: null,
    };
    api.set(`GET ${userApi}`, { status: 200, body: noEmail });
    await page.goto(userPath());
    await hydrated(page);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "User with no email",
    );
    await page.getByRole("button", { name: "Delete user" }).click();
    await expect(
      page.getByLabel(`Type ${sampleUser.id} to confirm`),
    ).toBeVisible();
  });

  test("end one session after a confirm", async ({ page, api }) => {
    api.set(
      `GET ${userApi}/sessions`,
      { status: 200, body: pageOf([session]) },
      { status: 200, body: pageOf([]) },
    );
    api.set(`DELETE ${userApi}/sessions/${session.id}`, { status: 204 });
    await page.goto(userPath());
    await hydrated(page);
    const sessions = section(page, "Sessions");
    await sessions.getByRole("button", { name: /^End the session/ }).click();
    const dialog = page.getByRole("dialog", { name: "End this session?" });
    await dialog.getByRole("button", { name: "End session" }).click();
    await expect(sessions).toContainText("The user is not signed in anywhere.");
    expect(api.sent(`DELETE ${userApi}/sessions/${session.id}`)).toHaveLength(
      1,
    );
    await expect(sessions.getByRole("status")).toHaveText("The session ended.");
  });

  test("end all sessions after a confirm", async ({ page, api }) => {
    api.set(`GET ${userApi}/sessions`, {
      status: 200,
      body: pageOf([session]),
    });
    api.set(`DELETE ${userApi}/sessions`, { status: 204 });
    await page.goto(userPath());
    await hydrated(page);
    await page.getByRole("button", { name: "End all sessions" }).click();
    await page
      .getByRole("dialog", { name: "End every session?" })
      .getByRole("button", { name: "End all sessions" })
      .click();
    await expect
      .poll(() => api.sent(`DELETE ${userApi}/sessions`).length)
      .toBe(1);
  });

  test("removing the last way to sign in is explained", async ({
    page,
    api,
  }) => {
    const identity = sampleUser.identities[0]!;
    api.set(
      `DELETE ${userApi}/identities/${identity.id}`,
      problem(409, "user.last_sign_in_method", "Last way to sign in"),
    );
    await page.goto(userPath());
    await hydrated(page);
    const identities = section(page, "Google and Apple accounts");
    await identities
      .getByRole("button", { name: "Remove the Google account" })
      .click();
    await page
      .getByRole("dialog", { name: "Remove the Google account?" })
      .getByRole("button", { name: "Remove account" })
      .click();
    await expect(identities.getByRole("alert")).toContainText(
      "This is the user's last way to sign in.",
    );
    await expect(
      identities.getByRole("button", { name: "Remove the Google account" }),
    ).toBeFocused();
  });

  test("removing an identity refreshes the user", async ({ page, api }) => {
    const identity = sampleUser.identities[0]!;
    api.set(
      `GET ${userApi}`,
      { status: 200, body: sampleUser },
      { status: 200, body: { ...sampleUser, identities: [] } },
    );
    api.set(`DELETE ${userApi}/identities/${identity.id}`, { status: 204 });
    await page.goto(userPath());
    await hydrated(page);
    const identities = section(page, "Google and Apple accounts");
    await identities
      .getByRole("button", { name: "Remove the Google account" })
      .click();
    await page
      .getByRole("dialog", { name: "Remove the Google account?" })
      .getByRole("button", { name: "Remove account" })
      .click();
    await expect(identities).toContainText(
      "No Google or Apple account is linked.",
    );
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  });

  test("a password set before verification shows the note, and Clear password sends null after a confirm", async ({
    page,
    api,
  }) => {
    const unproven: User = {
      ...sampleUser,
      password_changed_at: "2026-12-01T09:00:00.000000Z",
    };
    api.set(
      `GET ${userApi}`,
      { status: 200, body: unproven },
      { status: 200, body: { ...unproven, has_password: false } },
    );
    api.set(`PATCH ${userApi}`, {
      status: 200,
      body: { ...unproven, has_password: false, password_changed_at: null },
    });
    await page.goto(userPath());
    await hydrated(page);
    const password = section(page, "Password");
    await expect(password).toContainText(
      "This password was set before the email was verified",
    );
    await password.getByRole("button", { name: "Clear password" }).click();
    await page
      .getByRole("dialog", { name: "Clear the password?" })
      .getByRole("button", { name: "Clear password" })
      .click();
    await expect(password).toContainText("No password is set.");
    expect(api.sent(`PATCH ${userApi}`)[0]!.body).toEqual({ password: null });
  });

  test("set a password after a confirm; a refused one shows on the field", async ({
    page,
    api,
  }) => {
    api.set(
      `PATCH ${userApi}`,
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "password",
            code: "too_short",
            detail: "Use at least 8 characters.",
          },
        ],
      }),
    );
    await page.goto(userPath());
    await hydrated(page);
    const password = section(page, "Password");
    await password.getByLabel("New password").fill("short");
    await password.getByRole("button", { name: "Set password" }).click();
    await page
      .getByRole("dialog", { name: "Set a new password?" })
      .getByRole("button", { name: "Set password" })
      .click();
    await expect(password).toContainText("Use at least 8 characters.");
    expect(api.sent(`PATCH ${userApi}`)[0]!.body).toEqual({
      password: "short",
    });
  });

  test("change the email; a taken one shows on the field", async ({
    page,
    api,
  }) => {
    api.set(
      `PATCH ${userApi}`,
      problem(409, "user.email_taken", "Email taken"),
    );
    await page.goto(userPath());
    await hydrated(page);
    const email = section(page, "Email");
    await email
      .getByRole("textbox", { name: "Email", exact: true })
      .fill("ada@users.example.com");
    await email.getByRole("button", { name: "Change email" }).click();
    await expect(email).toContainText(
      "Another user of this project has this email.",
    );
    expect(api.sent(`PATCH ${userApi}`)[0]!.body).toEqual({
      email: "ada@users.example.com",
    });
  });

  test("marking an email verified warns first", async ({ page, api }) => {
    const unverified: User = {
      ...sampleUser,
      email_verified: false,
      email_verified_at: null,
    };
    api.set(`GET ${userApi}`, { status: 200, body: unverified });
    api.set(`PATCH ${userApi}`, { status: 200, body: sampleUser });
    await page.goto(userPath());
    await hydrated(page);
    await expect(section(page, "Password")).toContainText(
      "The email is not verified, so this password may have been set",
    );
    await section(page, "Email")
      .getByRole("button", { name: "Mark as verified" })
      .click();
    const dialog = page.getByRole("dialog", {
      name: "Mark the email as verified?",
    });
    await expect(dialog).toContainText("The password stays as it is");
    await dialog.getByRole("button", { name: "Mark as verified" }).click();
    expect(api.sent(`PATCH ${userApi}`)[0]!.body).toEqual({
      email_verified: true,
    });
  });

  test("an unknown user shows not found with a link back", async ({
    page,
    api,
  }) => {
    const missing = "usr_01jf8k2m4q0000000000000009";
    api.set(
      `GET /v1/auth/users/${missing}`,
      problem(404, "user.not_found", "User not found"),
    );
    await page.goto(userPath(missing));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "This user was not found." }),
    ).toBeVisible();
    await page.getByRole("link", { name: "Back to users" }).click();
    await expect(page).toHaveTitle("Auth users · Orvano");

    // A malformed ID sends no call.
    await page.goto(userPath("nope"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "This user was not found." }),
    ).toBeVisible();
    expect(api.sent("GET /v1/auth/users/nope")).toHaveLength(0);
  });

  test("a viewer reads everything with the controls off", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set(`GET ${userApi}/sessions`, {
      status: 200,
      body: pageOf([session]),
    });
    await page.goto(userPath());
    await hydrated(page);
    await expect(
      page.getByText(
        "You can read this user. Developers and admins can change them.",
      ),
    ).toBeVisible();
    await expect(section(page, "Labels")).toContainText("pro");
    await expect(
      page.getByRole("button", { name: "Remove label pro" }),
    ).toHaveCount(0);
    await expect(page.getByLabel("Add a label")).toBeDisabled();
    await expect(
      section(page, "Email").getByRole("textbox", {
        name: "Email",
        exact: true,
      }),
    ).toBeDisabled();
    await expect(page.getByLabel("New password")).toBeDisabled();
    await expect(
      page.getByRole("button", { name: "Block user" }),
    ).toBeDisabled();
    await expect(
      page.getByRole("button", { name: "Delete user" }),
    ).toBeDisabled();
    await expect(
      page.getByRole("button", { name: "Remove the Google account" }),
    ).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: /^End the session/ }),
    ).toHaveCount(0);
    await expect(section(page, "Sessions")).toContainText("203.0.113.7");
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`passes axe in ${colorScheme}`, async ({ page, api }) => {
      api.set(`GET ${userApi}/sessions`, {
        status: 200,
        body: pageOf([session]),
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(userPath());
      await hydrated(page);
      await expect(section(page, "Sessions")).toContainText("203.0.113.7");
      await axe(page);
    });
  }
});
