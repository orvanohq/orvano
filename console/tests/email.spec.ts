import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";

import type {
  EmailSend,
  EmailTopic,
  SmtpSettings,
  TopicSubscriber,
} from "@orvano/management";

import {
  expect,
  noSmtpSettings,
  type ApiMock,
  page as apiPage,
  problem,
  sampleProject,
  sampleTemplates,
  sampleUser,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const sendPath = projectPath("/project/email/");
const topicsPath = projectPath("/project/email/topics/");
const smtpPath = projectPath("/project/email/smtp/");

const news: EmailTopic = {
  id: "tpc_01jf8k2m4q0000000000000001",
  key: "news",
  name: "Product news",
  description: "What we shipped this month.",
  self_service: true,
  subscriber_count: 3,
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
};

const billing: EmailTopic = {
  ...news,
  id: "tpc_01jf8k2m4q0000000000000002",
  key: "billing",
  name: "Billing",
  description: null,
  self_service: false,
  subscriber_count: 0,
};

const userSend: EmailSend = {
  id: "snd_01jf8k2m4q0000000000000001",
  topic: null,
  user_ids: [sampleUser.id],
  template: null,
  subject: "Your order shipped",
  status: "queued",
  error: null,
  recipients: { estimated: 1, queued: 0, sent: 0, failed: 0, skipped: 0 },
  send_at: "2026-12-10T12:00:00.000000Z",
  canceled_at: null,
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
};

const doneSend: EmailSend = {
  ...userSend,
  status: "done",
  recipients: { estimated: 1, queued: 0, sent: 1, failed: 0, skipped: 0 },
};

const topicSend: EmailSend = {
  ...userSend,
  id: "snd_01jf8k2m4q0000000000000002",
  topic: "news",
  user_ids: null,
  subject: "December news",
  status: "sending",
  error: null,
  recipients: { estimated: 3, queued: 1, sent: 1, failed: 0, skipped: 1 },
};

const grace: TopicSubscriber = {
  user_id: sampleUser.id,
  email: sampleUser.email,
  state: "subscribed",
  changed_by: "user",
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
};

const linus: TopicSubscriber = {
  user_id: "usr_01jf8k2m4q0000000000000002",
  email: "linus@users.example.com",
  state: "opted_out",
  changed_by: "link",
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-11T09:00:00.000000Z",
};

const projectSmtp: SmtpSettings = {
  configured: true,
  host: "smtp.recipes.example",
  port: 587,
  security: "starttls",
  username: "mailer",
  has_password: true,
  from_address: "hello@recipes.example",
  from_name: "Recipes",
  updated_at: "2026-12-10T10:00:00.000000Z",
};

function ok(body: unknown, status = 200) {
  return { status, body };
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

function region(page: Page, name: string) {
  return page.getByRole("region", { name, exact: true });
}

test.describe("email page, tabs (spec 0054, AC-27)", () => {
  test("replaces the stub with Send, Templates, Topics, Log and SMTP tabs that keep the Email rail item current", async ({
    page,
  }) => {
    await page.goto(sendPath);
    await hydrated(page);
    await expect(page).toHaveTitle("Email · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("Email");
    await expect(page.getByText("isn't built yet")).toHaveCount(0);
    const tabs = page.getByRole("navigation", { name: "Email pages" });
    await expect(tabs.getByRole("link")).toHaveText([
      "Send",
      "Templates",
      "Topics",
      "Log",
      "SMTP",
    ]);
    await expect(tabs.getByRole("link", { name: "Send" })).toHaveAttribute(
      "aria-current",
      "page",
    );

    await tabs.getByRole("link", { name: "Topics" }).click();
    await expect(page).toHaveURL(
      /\/console\/project\/email\/topics\/\?project=/,
    );
    await expect(page).toHaveTitle("Email topics · Orvano");
    await expect(region(page, "Topics")).toBeVisible();
    await expect(
      page
        .getByRole("navigation", { name: "Project" })
        .getByRole("link", { name: "Email" }),
    ).toHaveAttribute("aria-current", "page");

    await tabs.getByRole("link", { name: "SMTP" }).click();
    await expect(page).toHaveTitle("Project SMTP · Orvano");
    await expect(region(page, "Project SMTP")).toBeVisible();
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds nothing on the three tabs, their dialogs and the subscribers sheet in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/email/topics", ok(apiPage([news, billing])));
      api.set("GET /v1/email/sends", ok(apiPage([topicSend, doneSend])));
      api.set("GET /v1/auth/users", ok(apiPage([sampleUser])));
      api.set(
        "GET /v1/email/topics/news/subscribers",
        ok(apiPage([grace, linus])),
      );
      api.set("GET /v1/email/project_smtp", ok(projectSmtp));
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });

      await page.goto(sendPath);
      await hydrated(page);
      await page.getByLabel("Find users by email").fill("grace");
      await page.getByRole("checkbox", { name: sampleUser.email! }).check();
      await page.getByLabel("Subject").fill("Hello {{email}}");
      await page
        .getByLabel("Text", { exact: true })
        .fill("Hi from {{app_name}}");
      await page.getByLabel("HTML (optional)").fill("<p>Hi</p>");
      await expect(
        region(page, "Recent sends").getByRole("row", {
          name: /December news/,
        }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Send", exact: true }).click();
      await expect(
        page.getByRole("dialog", { name: "Send this email?" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Cancel" }).click();

      await page.goto(topicsPath);
      await hydrated(page);
      await expect(
        region(page, "Topics").getByRole("row", { name: /news/ }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "New topic" }).click();
      await expect(
        page.getByRole("dialog", { name: "New topic" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Cancel" }).click();
      await page.getByRole("button", { name: "Delete news" }).click();
      await expect(
        page.getByRole("dialog", { name: "Delete the news topic?" }),
      ).toBeVisible();
      await axe(page);
      await page.keyboard.press("Escape");
      await page.getByRole("button", { name: "Subscribers of news" }).click();
      await expect(
        page
          .getByRole("dialog", { name: "Subscribers of Product news" })
          .getByRole("row", { name: /grace/ }),
      ).toBeVisible();
      await axe(page);
      await page.keyboard.press("Escape");

      await page.goto(smtpPath);
      await hydrated(page);
      await expect(page.getByLabel("Host")).toHaveValue("smtp.recipes.example");
      await axe(page);
    });

    test(`a viewer reads every tab with no controls, and axe finds nothing in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      asRole(api, "viewer");
      api.set("GET /v1/email/topics", ok(apiPage([news])));
      api.set("GET /v1/email/sends", ok(apiPage([topicSend])));
      api.set("GET /v1/email/topics/news/subscribers", ok(apiPage([grace])));
      api.set("GET /v1/email/project_smtp", ok(projectSmtp));
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });

      await page.goto(sendPath);
      await hydrated(page);
      await expect(
        page.getByText(
          "Viewers can read the sends below. Developers and admins can send email.",
        ),
      ).toBeVisible();
      await expect(page.getByRole("button", { name: "Send" })).toHaveCount(0);
      await expect(
        region(page, "Recent sends").getByRole("row", {
          name: /December news/,
        }),
      ).toBeVisible();
      await axe(page);

      await page.goto(topicsPath);
      await hydrated(page);
      const topics = region(page, "Topics");
      await expect(topics.getByRole("row", { name: /news/ })).toBeVisible();
      await expect(page.getByRole("button", { name: "New topic" })).toHaveCount(
        0,
      );
      await expect(page.getByRole("button", { name: "Edit news" })).toHaveCount(
        0,
      );
      await expect(
        page.getByRole("button", { name: "Delete news" }),
      ).toHaveCount(0);
      await axe(page);
      await page.getByRole("button", { name: "Subscribers of news" }).click();
      const sheet = page.getByRole("dialog", {
        name: "Subscribers of Product news",
      });
      await expect(sheet.getByRole("row", { name: /grace/ })).toBeVisible();
      await expect(sheet.getByRole("button", { name: /^Remove/ })).toHaveCount(
        0,
      );
      await page.keyboard.press("Escape");

      await page.goto(smtpPath);
      await hydrated(page);
      const smtp = region(page, "Project SMTP");
      await expect(smtp.getByText("smtp.recipes.example")).toBeVisible();
      await expect(
        smtp.getByText("Only admins can change the project's SMTP settings."),
      ).toBeVisible();
      await expect(smtp.getByRole("textbox")).toHaveCount(0);
      await expect(smtp.getByRole("button")).toHaveCount(0);
      await axe(page);
    });
  }
});

test.describe("email page, Send (spec 0054, AC-27)", () => {
  test("sends to chosen users after a confirm that names the count, then follows the status", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/auth/users", ok(apiPage([sampleUser])));
    api.set("POST /v1/email/sends", ok(userSend, 201));
    api.set(`GET /v1/email/sends/${userSend.id}`, ok(doneSend));
    api.set("GET /v1/email/sends", ok(apiPage([])), ok(apiPage([doneSend])));
    await page.goto(sendPath);
    await hydrated(page);

    // Nothing chosen: the search field says so and takes focus.
    await page.getByLabel("Subject").fill("Your order shipped");
    await page.getByLabel("Text", { exact: true }).fill("Hi {{email}}");
    await page.getByRole("button", { name: "Send", exact: true }).click();
    await expect(page.getByText("Choose at least one user.")).toBeVisible();
    await expect(page.getByLabel("Find users by email")).toBeFocused();

    // A topic only variable in a user send is refused before any call.
    await page.getByLabel("Find users by email").fill("grace");
    await page.getByRole("checkbox", { name: sampleUser.email! }).check();
    await expect(
      page.getByRole("heading", { name: "Chosen: 1 user" }),
    ).toBeVisible();
    await page
      .getByLabel("Text", { exact: true })
      .fill("Leave: {{unsubscribe_url}}");
    await page.getByRole("button", { name: "Send", exact: true }).click();
    await expect(
      page.getByText("{{unsubscribe_url}} works only in a topic send."),
    ).toBeVisible();
    expect(api.sent("POST /v1/email/sends")).toHaveLength(0);
    expect(
      api
        .sent("GET /v1/auth/users")
        .some((r) => r.search.includes("search=grace")),
    ).toBe(true);

    // The preview fills the variables in.
    await page.getByLabel("Text", { exact: true }).fill("Hi {{email}}");
    await expect(
      page
        .getByRole("region", { name: "Preview" })
        .getByLabel("Preview of the text part"),
    ).toHaveText(`Hi ${sampleUser.email}`);

    await page.getByRole("button", { name: "Send", exact: true }).click();
    const confirm = page.getByRole("dialog", { name: "Send this email?" });
    await expect(confirm).toContainText("It goes to 1 user now");
    await confirm.getByRole("button", { name: "Send email" }).click();
    await expect(confirm).toBeHidden();

    expect(api.sent("POST /v1/email/sends")[0]!.body).toEqual({
      user_ids: [sampleUser.id],
      subject: "Your order shipped",
      text: "Hi {{email}}",
    });
    expect(api.sent("POST /v1/email/sends")[0]!.headers["orvano-project"]).toBe(
      sampleProject.id,
    );
    const status = page.getByRole("status").filter({ hasText: "Done" });
    await expect(status).toContainText("1 sent");
    await expect(page.getByText(userSend.id)).toBeVisible();
    await expect(
      region(page, "Recent sends").getByRole("row", {
        name: /Your order shipped/,
      }),
    ).toBeVisible();
    // The form is empty again, so a second click cannot send it twice.
    await expect(page.getByLabel("Subject")).toHaveValue("");
  });

  test("sends to a topic, naming its subscriber count, with the unsubscribe footer in the preview", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/topics", ok(apiPage([news, billing])));
    api.set("POST /v1/email/sends", ok(topicSend, 201));
    api.set(`GET /v1/email/sends/${topicSend.id}`, ok(topicSend));
    await page.goto(sendPath);
    await hydrated(page);

    await page.getByRole("radio", { name: "A topic's subscribers" }).check();
    await expect(page.getByText("{{unsubscribe_url}}").first()).toBeVisible();
    await page.getByLabel("Subject").fill("December news");
    await page
      .getByLabel("Text", { exact: true })
      .fill("Hello from {{topic_name}}");
    await page.getByRole("button", { name: "Send", exact: true }).click();
    await expect(page.getByText("Choose a topic.")).toBeVisible();

    await page.getByRole("combobox", { name: "Topic" }).click();
    await page.getByRole("option", { name: /Product news/ }).click();
    const text = page.getByLabel("Preview of the text part");
    await expect(text).toContainText("Hello from Product news");
    await expect(text).toContainText(
      "You get this email because you subscribed to Product news.",
    );

    await page.getByRole("button", { name: "Send", exact: true }).click();
    const confirm = page.getByRole("dialog", { name: "Send this email?" });
    await expect(confirm).toContainText(
      "It goes to the 3 subscribers of Product news",
    );
    await confirm.getByRole("button", { name: "Send email" }).click();
    await expect(confirm).toBeHidden();
    expect(api.sent("POST /v1/email/sends")[0]!.body).toEqual({
      topic: "news",
      subject: "December news",
      text: "Hello from {{topic_name}}",
    });
    await expect(
      page.getByRole("status").filter({ hasText: "Sending" }),
    ).toContainText("1 skipped");
  });

  test("shows the daily limit and SMTP refusals in the server's words", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/auth/users", ok(apiPage([sampleUser])));
    api.set(
      "POST /v1/email/sends",
      problem(
        429,
        "email.send_limit_reached",
        "This send would pass the daily limit of 10000 recipients. Room frees up after Dec 11, 13:00 UTC.",
      ),
      problem(
        409,
        "email.smtp_not_configured",
        "Neither this project nor the instance has SMTP settings.",
      ),
    );
    await page.goto(sendPath);
    await hydrated(page);
    await page.getByLabel("Find users by email").fill("grace");
    await page.getByRole("checkbox", { name: sampleUser.email! }).check();
    await page.getByLabel("Subject").fill("Hi");
    await page.getByLabel("Text", { exact: true }).fill("Hi");

    for (const detail of [
      "This send would pass the daily limit of 10000 recipients.",
      "Neither this project nor the instance has SMTP settings.",
    ]) {
      await page.getByRole("button", { name: "Send", exact: true }).click();
      await page
        .getByRole("dialog", { name: "Send this email?" })
        .getByRole("button", { name: "Send email" })
        .click();
      await expect(
        page.getByRole("alert").filter({ hasText: detail }),
      ).toBeVisible();
      await expect(
        page.getByRole("button", { name: "Send", exact: true }),
      ).toBeFocused();
    }
  });

  test("puts a field refusal on its field", async ({ page, api }) => {
    api.set("GET /v1/auth/users", ok(apiPage([sampleUser])));
    api.set(
      "POST /v1/email/sends",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "reply_to",
            code: "invalid",
            detail: "Enter a valid reply to address.",
          },
        ],
      }),
    );
    await page.goto(sendPath);
    await hydrated(page);
    await page.getByLabel("Find users by email").fill("grace");
    await page.getByRole("checkbox", { name: sampleUser.email! }).check();
    await page.getByLabel("Subject").fill("Hi");
    await page.getByLabel("Text", { exact: true }).fill("Hi");
    await page.getByLabel("Reply to (optional)").fill("help@example.com");
    await page.getByRole("button", { name: "Send", exact: true }).click();
    await page
      .getByRole("dialog", { name: "Send this email?" })
      .getByRole("button", { name: "Send email" })
      .click();
    await expect(
      page.getByText("Enter a valid reply to address."),
    ).toBeVisible();
    await expect(page.getByLabel("Reply to (optional)")).toBeFocused();
    expect(api.sent("POST /v1/email/sends")[0]!.body).toMatchObject({
      reply_to: "help@example.com",
    });
  });

  test("warns when no SMTP settings exist", async ({ page, api }) => {
    api.set(
      "GET /v1/email/auth_templates",
      ok({ ...sampleTemplates, smtp_configured: false }),
    );
    await page.goto(sendPath);
    await expect(
      page.getByText(
        "Email cannot be sent until SMTP is set up for this project or the instance.",
      ),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "Open the SMTP tab" }),
    ).toHaveAttribute(
      "href",
      `/console/project/email/smtp/?project=${sampleProject.id}`,
    );
  });
});

test.describe("email page, Topics (spec 0054, AC-27)", () => {
  test("lists the topics with key, name, self service and subscribers", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/topics", ok(apiPage([billing, news])));
    await page.goto(topicsPath);
    const row = region(page, "Topics").getByRole("row", { name: /news/ });
    await expect(row.getByRole("cell").nth(0)).toHaveText("news");
    await expect(row.getByRole("cell").nth(1)).toContainText("Product news");
    await expect(row.getByRole("cell").nth(2)).toHaveText("Yes");
    await expect(row.getByRole("cell").nth(3)).toHaveText("3");
    await expect(
      region(page, "Topics")
        .getByRole("row", { name: /billing/ })
        .getByRole("cell")
        .nth(2),
    ).toHaveText("No");
  });

  test("creates a topic, showing a taken key on its field", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/email/topics", ok(apiPage([])), ok(apiPage([news])));
    api.set(
      "POST /v1/email/topics",
      problem(409, "email.topic_exists", "That topic key is taken."),
      ok(news, 201),
    );
    await page.goto(topicsPath);
    await hydrated(page);
    await expect(
      region(page, "Topics").getByText("No topics yet"),
    ).toBeVisible();

    await page.getByRole("button", { name: "New topic" }).click();
    const dialog = page.getByRole("dialog", { name: "New topic" });
    await expect(
      dialog.getByRole("checkbox", { name: "Users may subscribe themselves" }),
    ).toBeChecked();
    await dialog.getByLabel("Key").fill("News!");
    await dialog.getByLabel("Name").fill("Product news");
    await dialog.getByRole("button", { name: "Create topic" }).click();
    await expect(
      dialog.getByText(/Use 1 to 63 lowercase letters/),
    ).toBeVisible();
    expect(api.sent("POST /v1/email/topics")).toHaveLength(0);

    await dialog.getByLabel("Key").fill("news");
    await dialog.getByRole("button", { name: "Create topic" }).click();
    await expect(
      dialog.getByText("This project already has a topic with this key."),
    ).toBeVisible();
    await expect(dialog.getByLabel("Key")).toBeFocused();

    await dialog.getByLabel("Description (optional)").fill("Monthly");
    await dialog
      .getByRole("checkbox", { name: "Users may subscribe themselves" })
      .uncheck();
    await dialog.getByRole("button", { name: "Create topic" }).click();
    await expect(dialog).toBeHidden();
    expect(api.sent("POST /v1/email/topics")[1]!.body).toEqual({
      key: "news",
      name: "Product news",
      description: "Monthly",
      self_service: false,
    });
    await expect(
      region(page, "Topics").getByRole("row", { name: /news/ }),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "New topic" })).toBeFocused();
  });

  test("edits only the changed fields, and an unchanged save sends nothing", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/topics", ok(apiPage([news])));
    api.set(
      "PATCH /v1/email/topics/news",
      ok({ ...news, name: "News", description: null }),
    );
    await page.goto(topicsPath);
    await hydrated(page);

    await page.getByRole("button", { name: "Edit news" }).click();
    let dialog = page.getByRole("dialog", { name: "Edit Product news" });
    await expect(dialog.getByLabel("Key")).toHaveCount(0);
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toBeHidden();
    expect(api.sent("PATCH /v1/email/topics/news")).toHaveLength(0);
    await expect(page.getByRole("button", { name: "Edit news" })).toBeFocused();

    await page.getByRole("button", { name: "Edit news" }).click();
    dialog = page.getByRole("dialog", { name: "Edit Product news" });
    await dialog.getByLabel("Name").fill("News");
    await dialog.getByLabel("Description (optional)").fill("");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toBeHidden();
    expect(api.sent("PATCH /v1/email/topics/news")[0]!.body).toEqual({
      name: "News",
      description: null,
    });
  });

  test("deletes a topic after a confirm that warns about opt outs", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/topics", ok(apiPage([news])), ok(apiPage([])));
    api.set("DELETE /v1/email/topics/news", { status: 204 });
    await page.goto(topicsPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Delete news" }).click();
    const confirm = page.getByRole("dialog", {
      name: "Delete the news topic?",
    });
    await expect(confirm).toContainText("opt outs included");
    const remove = confirm.getByRole("button", { name: "Delete topic" });
    await expect(remove).toBeDisabled();
    await confirm.getByLabel("Type news to confirm").fill("news");
    await remove.click();
    await expect(confirm).toBeHidden();
    expect(api.sent("DELETE /v1/email/topics/news")).toHaveLength(1);
    await expect(
      region(page, "Topics").getByText("No topics yet"),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "New topic" })).toBeFocused();
    await expect(page.locator("#palette-announcer")).toHaveText(
      "The news topic is deleted.",
    );
  });

  test("shows a topic's subscribers and removes a subscribed one, keeping opt outs", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/email/topics", ok(apiPage([news])));
    api.set(
      "GET /v1/email/topics/news/subscribers",
      ok(apiPage([grace, linus])),
      ok(apiPage([linus])),
    );
    api.set(`DELETE /v1/email/topics/news/subscribers/${grace.user_id}`, {
      status: 204,
    });
    await page.goto(topicsPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Subscribers of news" }).click();
    const sheet = page.getByRole("dialog", {
      name: "Subscribers of Product news",
    });
    const graceRow = sheet.getByRole("row", { name: /grace/ });
    await expect(graceRow).toContainText("Subscribed");
    await expect(graceRow).toContainText("The user, in the app");
    const linusRow = sheet.getByRole("row", { name: /linus/ });
    await expect(linusRow).toContainText("Opted out");
    await expect(linusRow).toContainText("The user, by unsubscribe link");
    await expect(linusRow.getByRole("button")).toHaveCount(0);
    await expect(sheet.getByRole("button", { name: /^Add/ })).toHaveCount(0);

    await graceRow
      .getByRole("button", { name: `Remove ${grace.email}` })
      .click();
    await expect(
      sheet.getByText(`Removed ${grace.email} from this topic.`),
    ).toBeVisible();
    await expect(sheet.getByRole("row", { name: /grace/ })).toHaveCount(0);
    expect(
      api.sent(`DELETE /v1/email/topics/news/subscribers/${grace.user_id}`),
    ).toHaveLength(1);

    await page.keyboard.press("Escape");
    await expect(sheet).toBeHidden();
    await expect(
      page.getByRole("button", { name: "Subscribers of news" }),
    ).toBeFocused();
  });
});

test.describe("email page, SMTP (spec 0054, AC-21, AC-27)", () => {
  test("an admin saves project settings, tests them and sees they replace the instance's", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/project_smtp", ok(noSmtpSettings));
    api.set(
      "PATCH /v1/email/project_smtp",
      ok({
        ...projectSmtp,
        username: null,
        has_password: false,
        from_name: null,
      }),
    );
    api.set(
      "POST /v1/email/project_smtp/test",
      ok({ to: signedIn.account.email }),
    );
    await page.goto(smtpPath);
    await hydrated(page);
    const smtp = region(page, "Project SMTP");
    await expect(
      smtp.getByText(
        "This project has no settings of its own, so the instance's settings send its email.",
        { exact: false },
      ),
    ).toBeVisible();
    await expect(
      smtp.getByRole("button", { name: "Send test email" }),
    ).toBeDisabled();
    await expect(smtp.getByText("Save the settings first.")).toBeVisible();

    await smtp.getByLabel("Host").fill("smtp.recipes.example");
    await smtp.getByLabel("Port").fill("587");
    await smtp.getByLabel("From address").fill("hello@recipes.example");
    await smtp.getByRole("button", { name: "Save" }).click();
    await expect(smtp.getByText("Saved.")).toBeVisible();
    expect(api.sent("PATCH /v1/email/project_smtp")[0]!.body).toEqual({
      host: "smtp.recipes.example",
      port: 587,
      security: "starttls",
      from_address: "hello@recipes.example",
    });
    await expect(
      smtp.getByText("This project's own settings below send its email.", {
        exact: false,
      }),
    ).toBeVisible();

    await expect(
      smtp.getByText(`To your account email, ${signedIn.account.email}`),
    ).toBeVisible();
    await smtp.getByRole("button", { name: "Send test email" }).click();
    await expect(
      smtp.getByText(
        `Sent. The mail server accepted the test email to ${signedIn.account.email}.`,
      ),
    ).toBeVisible();
    const sent = api.sent("POST /v1/email/project_smtp/test")[0]!;
    expect(sent.body ?? null).toBeNull();
    expect(sent.headers["orvano-project"]).toBe(sampleProject.id);
  });

  test("shows the private host refusal and the mail server's error from a test", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/project_smtp", ok(projectSmtp));
    api.set(
      "POST /v1/email/project_smtp/test",
      problem(
        502,
        "email.smtp_failed",
        "The SMTP host resolves to a private address.",
      ),
    );
    await page.goto(smtpPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Send test email" }).click();
    const alert = page.getByRole("alert").filter({
      hasText: "The test email could not be sent",
    });
    await expect(alert).toContainText(
      "The SMTP host resolves to a private address.",
    );
  });

  test("says on the field that a project's server needs encryption", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/email/project_smtp",
      ok({ ...projectSmtp, security: "none" }),
    );
    const refusal =
      "A project's own SMTP server needs an encrypted connection: choose starttls or tls.";
    api.set(
      "PATCH /v1/email/project_smtp",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "security",
            code: "encryption_required",
            detail: refusal,
          },
        ],
      }),
    );
    await page.goto(smtpPath);
    await hydrated(page);
    const security = page.getByLabel("Security");
    await expect(security).toHaveAccessibleDescription(/None is refused/);
    await page.getByLabel("Host").fill("smtp2.recipes.example");
    await page.getByRole("button", { name: "Save" }).click();
    await expect(page.getByText(refusal)).toBeVisible();
    await expect(security).toHaveAccessibleDescription(/encrypted/);
  });

  test("an admin removes the settings after a confirm", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/email/project_smtp", ok(projectSmtp));
    api.set("DELETE /v1/email/project_smtp", { status: 204 });
    await page.goto(smtpPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Remove SMTP settings" }).click();
    const confirm = page.getByRole("dialog", {
      name: "Remove this project's SMTP settings?",
    });
    await confirm.getByRole("button", { name: "Remove settings" }).click();
    await expect(confirm).toBeHidden();
    expect(api.sent("DELETE /v1/email/project_smtp")).toHaveLength(1);
    await expect(page.getByLabel("Host")).toHaveValue("");
    await expect(page.getByLabel("Host")).toBeFocused();
    await expect(
      page.getByRole("button", { name: "Remove SMTP settings" }),
    ).toHaveCount(0);
  });

  test("a developer reads the settings only, and is told when neither the project nor the instance has any", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set(
      "GET /v1/email/auth_templates",
      ok({ ...sampleTemplates, smtp_configured: false }),
    );
    await page.goto(smtpPath);
    const smtp = region(page, "Project SMTP");
    await expect(
      smtp.getByText(
        "Neither this project nor the instance has SMTP settings, so this project cannot send email yet.",
      ),
    ).toBeVisible();
    await expect(
      smtp.getByText("This project has no SMTP settings of its own."),
    ).toBeVisible();
    await expect(smtp.getByRole("button")).toHaveCount(0);
    expect(api.sent("PATCH /v1/email/project_smtp")).toHaveLength(0);
  });
});
