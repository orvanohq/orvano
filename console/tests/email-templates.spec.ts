import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type {
  EmailMessage,
  EmailSend,
  EmailTemplate,
  EmailTemplateSummary,
  EmailTopic,
} from "@orvano/management";

import {
  expect,
  type ApiMock,
  page as apiPage,
  problem,
  sampleUser,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectId, projectPath } from "./helpers";

// One fixed moment and zone, so the schedule picker and the confirm read the same every run.
const now = new Date("2026-12-11T10:00:00Z");
test.use({ timezoneId: "Europe/Berlin" });

const sendPath = projectPath("/project/email/");
const templatesPath = projectPath("/project/email/templates/");
const logPath = projectPath("/project/email/log/");
const editorPath = (key: string) =>
  `${projectPath("/project/email/template/")}&key=${key}`;

const shipped: EmailTemplate = {
  id: "tpl_01jf8k2m4q0000000000000001",
  key: "order_shipped",
  name: "Order shipped",
  description: "After checkout.",
  subject: "Order {{order_id}} shipped",
  text: "Hi {{email}}, order {{order_id}} ships via {{carrier}}.",
  html: "<p>Order {{order_id}} ships via {{carrier}}.</p>",
  variables: ["carrier", "order_id"],
  topic_only: false,
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
};

const digest: EmailTemplate = {
  ...shipped,
  id: "tpl_01jf8k2m4q0000000000000002",
  key: "weekly_digest",
  name: "Weekly digest",
  description: null,
  subject: "This week at {{app_name}}",
  text: "News for {{topic_name}}. Leave: {{unsubscribe_url}}",
  html: null,
  variables: [],
  topic_only: true,
};

function summary(t: EmailTemplate): EmailTemplateSummary {
  return {
    id: t.id,
    key: t.key,
    name: t.name,
    description: t.description,
    subject: t.subject,
    variables: t.variables,
    topic_only: t.topic_only,
    created_at: t.created_at,
    updated_at: t.updated_at,
  };
}

const news: EmailTopic = {
  id: "tpc_01jf8k2m4q0000000000000001",
  key: "news",
  name: "Product news",
  description: null,
  self_service: true,
  subscriber_count: 3,
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
};

const scheduled: EmailSend = {
  id: "snd_01jf8k2m4q0000000000000003",
  topic: "news",
  user_ids: null,
  template: "weekly_digest",
  subject: "This week at {{app_name}}",
  status: "scheduled",
  error: null,
  recipients: { estimated: 3, queued: 0, sent: 0, failed: 0, skipped: 0 },
  send_at: "2026-12-12T08:00:00.000000Z",
  canceled_at: null,
  created_at: "2026-12-11T09:00:00.000000Z",
  updated_at: "2026-12-11T09:00:00.000000Z",
};

const canceled: EmailSend = {
  ...scheduled,
  status: "canceled",
  error: "Canceled by a member.",
  canceled_at: "2026-12-11T10:00:00.000000Z",
};

const userSend: EmailSend = {
  ...scheduled,
  id: "snd_01jf8k2m4q0000000000000004",
  topic: null,
  user_ids: [sampleUser.id],
  template: "order_shipped",
  subject: "Order {{order_id}} shipped",
};

const sentEmail: EmailMessage = {
  id: "eml_01jf8k2m4q0000000000000001",
  send_id: userSend.id,
  kind: "send",
  to: sampleUser.email!,
  user_id: sampleUser.id,
  status: "sent",
  attempts: 1,
  error: null,
  created_at: "2026-12-11T09:30:00.000000Z",
  updated_at: "2026-12-11T09:30:05.000000Z",
  sent_at: "2026-12-11T09:30:05.000000Z",
};

const failedEmail: EmailMessage = {
  ...sentEmail,
  id: "eml_01jf8k2m4q0000000000000002",
  send_id: null,
  kind: "verification",
  to: "linus@users.example.com",
  user_id: null,
  status: "failed",
  attempts: 8,
  error: "550 5.1.1 mailbox unavailable",
  sent_at: null,
};

function ok(body: unknown, status = 200) {
  return { status, body };
}

function asRole(api: ApiMock, role: "viewer" | "developer") {
  api.set("GET /v1/account/session", ok({ ...signedIn, role }));
}

async function open(page: Page, path: string) {
  await page.clock.setFixedTime(now);
  await page.goto(path);
  await hydrated(page);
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

function textPreview(page: Page) {
  return page.getByLabel("Preview of the text part");
}

test.describe("email page, Templates (spec 0056, AC-20)", () => {
  test("lists the templates with key, name, subject, variables and the day they changed", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/email/templates",
      ok(apiPage([summary(shipped), summary(digest)])),
    );
    await open(page, templatesPath);
    await expect(page).toHaveTitle("Email templates · Orvano");
    const table = region(page, "Templates");
    const row = table.getByRole("row", { name: /order_shipped/ });
    await expect(row).toContainText("Order shipped");
    await expect(row).toContainText("Order {{order_id}} shipped");
    await expect(row).toContainText("carrier");
    await expect(row).toContainText("order_id");
    await expect(row).toContainText("22 hours ago");
    await expect(
      table.getByRole("row", { name: /weekly_digest/ }),
    ).toContainText("Topic sends only");
    await expect(
      row.getByRole("link", { name: "order_shipped" }),
    ).toHaveAttribute(
      "href",
      /\/console\/project\/email\/template\/\?project=.*&key=order_shipped/,
    );
  });

  test("creates a template from its key and name, shows a taken key on its field, then opens the editor", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set(
      "POST /v1/email/templates",
      problem(409, "email.template_exists", "The key is taken."),
      ok({ ...shipped, subject: "Order shipped", variables: [] }, 201),
    );
    api.set(
      "GET /v1/email/templates/order_shipped",
      ok({ ...shipped, subject: "Order shipped" }),
    );
    await open(page, templatesPath);
    await page.getByRole("button", { name: "New template" }).click();
    const dialog = page.getByRole("dialog", { name: "New template" });
    await dialog.getByLabel("Key").fill("Order Shipped");
    await dialog.getByLabel("Name").fill("Order shipped");
    await dialog.getByRole("button", { name: "Create template" }).click();
    await expect(
      dialog.getByText("Use lowercase letters, digits, _ and -"),
    ).toBeVisible();
    expect(api.sent("POST /v1/email/templates")).toHaveLength(0);

    await dialog.getByLabel("Key").fill("order_shipped");
    await dialog.getByRole("button", { name: "Create template" }).click();
    await expect(
      dialog.getByText("This project already has a template with this key."),
    ).toBeVisible();
    await expect(dialog.getByLabel("Key")).toBeFocused();

    await dialog.getByRole("button", { name: "Create template" }).click();
    await expect(page).toHaveURL(
      /\/project\/email\/template\/\?project=.*&key=order_shipped/,
    );
    await expect(page).toHaveTitle("Email template · Orvano");
    expect(api.sent("POST /v1/email/templates")[1]!.body).toEqual({
      key: "order_shipped",
      name: "Order shipped",
      subject: "Order shipped",
      text: "Hello,\n\nWrite your message here.\n\nThe {{app_name}} team",
    });
    // The editor sits under the Templates tab.
    await expect(
      page
        .getByRole("navigation", { name: "Email pages" })
        .getByRole("link", { name: "Templates" }),
    ).toHaveAttribute("aria-current", "true");
  });

  test("the editor previews with sample values, saves only the changed fields and sends a test with the values", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/email/templates/order_shipped", ok(shipped));
    const edited = { ...shipped, subject: "Your order {{order_id}} shipped" };
    api.set("PATCH /v1/email/templates/order_shipped", ok(edited));
    api.set(
      "POST /v1/email/templates/order_shipped/test",
      ok({ to: signedIn.account.email, sent_at: now.toISOString() }),
    );
    await open(page, editorPath("order_shipped"));
    await expect(
      page.getByRole("heading", { name: "Order shipped" }),
    ).toBeVisible();
    await expect(page.getByLabel("Name")).toHaveValue("Order shipped");

    // A variable with no sample shows as its name in brackets, as the test send renders it.
    await expect(textPreview(page)).toHaveText(
      `Hi ${signedIn.account.email}, order [order_id] ships via [carrier].`,
    );
    await page.getByLabel("{{order_id}}").fill("A-1");
    await expect(textPreview(page)).toHaveText(
      `Hi ${signedIn.account.email}, order A-1 ships via [carrier].`,
    );
    await expect(
      page
        .frameLocator('iframe[title="Preview of the HTML part"]')
        .locator("p"),
    ).toHaveText("Order A-1 ships via [carrier].");

    // A brace pair that is not a variable is named, since it is sent as written.
    await page
      .getByLabel("Subject")
      .fill("Your order {{order_id}} shipped {{OrderId}}");
    await expect(
      page.getByText("Not a variable, so it stays as written"),
    ).toContainText("{{OrderId}}");
    await page.getByLabel("Subject").fill("Your order {{order_id}} shipped");
    await expect(
      page.getByRole("button", { name: "Send test to me" }),
    ).toBeDisabled();
    await expect(
      page.getByText(
        "Save your changes first: the test sends the saved version.",
      ),
    ).toBeVisible();
    await page.getByRole("button", { name: "Save" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Saved." }),
    ).toBeVisible();
    expect(
      api.sent("PATCH /v1/email/templates/order_shipped")[0]!.body,
    ).toEqual({
      subject: "Your order {{order_id}} shipped",
    });

    await page.getByRole("button", { name: "Send test to me" }).click();
    await expect(
      page.getByText(
        `Sent. The mail server accepted the test email to ${signedIn.account.email}.`,
      ),
    ).toBeVisible();
    expect(
      api.sent("POST /v1/email/templates/order_shipped/test")[0]!.body,
    ).toEqual({ variables: { order_id: "A-1" } });
  });

  test("clearing the description and the HTML sends null, and an unchanged save sends nothing", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/email/templates/order_shipped", ok(shipped));
    api.set(
      "PATCH /v1/email/templates/order_shipped",
      ok({ ...shipped, description: null, html: null }),
    );
    await open(page, editorPath("order_shipped"));
    await page.getByLabel("Description (optional)").fill("");
    await page.getByLabel("HTML (optional)").fill("");
    await page.getByRole("button", { name: "Save" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Saved." }),
    ).toBeVisible();
    expect(
      api.sent("PATCH /v1/email/templates/order_shipped")[0]!.body,
    ).toEqual({
      description: null,
      html: null,
    });
    await expect(
      page.getByText("No HTML part: the email is sent as text only."),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  test("asks before leaving with unsaved changes, and deletes after a confirm", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/email/templates/order_shipped", ok(shipped));
    api.set("DELETE /v1/email/templates/order_shipped", ok(undefined, 204));
    await open(page, editorPath("order_shipped"));

    await page.getByLabel("Name").fill("Order on its way");
    const back = page.getByRole("link", { name: "All templates" });
    await back.click();
    const discard = page.getByRole("dialog", {
      name: "Discard unsaved changes?",
    });
    await expect(discard).toContainText("order_shipped");
    await discard.getByRole("button", { name: "Cancel" }).click();
    await expect(discard).toBeHidden();
    await expect(back).toBeFocused();
    await expect(page).toHaveURL(/key=order_shipped/);
    await expect(page.getByLabel("Name")).toHaveValue("Order on its way");

    await page.getByRole("button", { name: "Delete" }).click();
    const confirm = page.getByRole("dialog", {
      name: "Delete the order_shipped template?",
    });
    await expect(confirm).toContainText("Sends already made keep their copy");
    await confirm.getByRole("button", { name: "Delete template" }).click();
    await expect(page).toHaveURL(/\/project\/email\/templates\/\?project=/);
    // The delete's own move passes the guard: it never asks (spec 0088 review).
    await expect(discard).toHaveCount(0);
    expect(api.sent("DELETE /v1/email/templates/order_shipped")).toHaveLength(
      1,
    );
  });

  test("a key the project does not have says so", async ({ page, api }) => {
    api.set(
      "GET /v1/email/templates/gone",
      problem(404, "email.template_not_found", "No such template."),
    );
    await open(page, editorPath("gone"));
    await expect(
      page.getByText("This project has no template with the key gone."),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "All templates" }),
    ).toBeVisible();
  });

  test("a viewer reads templates with no controls", async ({ page, api }) => {
    asRole(api, "viewer");
    api.set("GET /v1/email/templates", ok(apiPage([summary(shipped)])));
    api.set("GET /v1/email/templates/order_shipped", ok(shipped));
    await open(page, templatesPath);
    await expect(
      page.getByText(
        "Developers and admins can create, change and delete templates.",
      ),
    ).toBeVisible();
    await expect(
      page.getByRole("button", { name: "New template" }),
    ).toHaveCount(0);

    await page.getByRole("link", { name: "order_shipped" }).click();
    await expect(page.getByLabel("Subject")).toHaveAttribute("readonly", "");
    await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: "Send test to me" }),
    ).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Delete" })).toHaveCount(0);
    // Sample values still work for reading the preview.
    await page.getByLabel("{{carrier}}").fill("DHL");
    await expect(textPreview(page)).toContainText("ships via DHL.");

    // Recent sends: View log for everyone, Cancel only for developers and admins.
    api.set("GET /v1/email/sends", ok(apiPage([scheduled])));
    await open(page, sendPath);
    const row = region(page, "Recent sends").getByRole("row", {
      name: /weekly_digest Scheduled/,
    });
    await expect(row.getByRole("link", { name: /View log/ })).toBeVisible();
    await expect(row.getByRole("button", { name: /^Cancel/ })).toHaveCount(0);
  });
});

test.describe("email page, Send with templates and a schedule (spec 0056, AC-20)", () => {
  test("sends a template with its values at a scheduled time, after a confirm that names it", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set(
      "GET /v1/email/templates",
      ok(apiPage([summary(shipped), summary(digest)])),
    );
    api.set("GET /v1/email/templates/order_shipped", ok(shipped));
    api.set("GET /v1/email/templates/weekly_digest", ok(digest));
    api.set("GET /v1/auth/users", ok(apiPage([sampleUser])));
    api.set("POST /v1/email/sends", ok(userSend, 201));
    api.set(`GET /v1/email/sends/${userSend.id}`, ok(userSend));
    await open(page, sendPath);

    await page.getByLabel("Find users by email").fill("grace");
    await page.getByRole("checkbox", { name: sampleUser.email! }).check();
    await page.getByRole("radio", { name: "Use a template" }).check();

    // A topic only template cannot go to users.
    await page.getByRole("combobox", { name: "Template" }).click();
    await page
      .getByRole("option", { name: "Weekly digest (weekly_digest)" })
      .click();
    await expect(
      page.getByText(
        "This template uses a topic variable, so it can only be sent to a topic.",
      ),
    ).toBeVisible();

    await page.getByRole("combobox", { name: "Template" }).click();
    await page
      .getByRole("option", { name: "Order shipped (order_shipped)" })
      .click();
    const values = page.getByRole("group", { name: "Values" });
    await expect(values.getByRole("textbox")).toHaveCount(2);

    // Every variable of the template needs a value before anything is sent.
    await page.getByRole("button", { name: "Send", exact: true }).click();
    await expect(
      page.getByText("Enter a value for {{carrier}}."),
    ).toBeVisible();
    await expect(page.getByLabel("{{carrier}}")).toBeFocused();
    expect(api.sent("POST /v1/email/sends")).toHaveLength(0);

    await page.getByLabel("{{carrier}}").fill("DHL");
    await page.getByLabel("{{order_id}}").fill("A-1");
    await expect(textPreview(page)).toHaveText(
      `Hi ${sampleUser.email}, order A-1 ships via DHL.`,
    );

    await page.getByRole("radio", { name: "Schedule" }).check();
    const sendAt = page.getByLabel("Send at");
    // It starts at least 2 minutes ahead, in the browser's zone, which is named.
    await expect(sendAt).toHaveValue("2026-12-11T11:02");
    await expect(
      page.getByText("In your time zone, Europe/Berlin."),
    ).toBeVisible();
    await sendAt.fill("2026-12-12T09:00");
    await page.getByRole("button", { name: "Schedule", exact: true }).click();
    const confirm = page.getByRole("dialog", { name: "Schedule this email?" });
    await expect(confirm).toContainText(
      "It goes to 1 user on Sat, Dec 12, 2026, 9:00 AM (Europe/Berlin)",
    );
    await confirm.getByRole("button", { name: "Schedule email" }).click();
    await expect(confirm).toBeHidden();
    expect(api.sent("POST /v1/email/sends")[0]!.body).toEqual({
      user_ids: [sampleUser.id],
      template: "order_shipped",
      variables: { carrier: "DHL", order_id: "A-1" },
      send_at: "2026-12-12T08:00:00.000Z",
    });
    await expect(
      page.getByRole("status").filter({ hasText: "Scheduled" }),
    ).toBeVisible();
  });

  test("written content finds its own variables, and a time past 30 days or in the past is refused", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/email/topics", ok(apiPage([news])));
    api.set("POST /v1/email/sends", ok({ ...scheduled, template: null }, 201));
    api.set(`GET /v1/email/sends/${scheduled.id}`, ok(scheduled));
    await open(page, sendPath);

    await page.getByRole("radio", { name: "A topic's subscribers" }).check();
    await page.getByRole("combobox", { name: "Topic" }).click();
    await page.getByRole("option", { name: /Product news/ }).click();
    await page.getByLabel("Subject").fill("Sale ends {{end_day}}");
    await page
      .getByLabel("Text", { exact: true })
      .fill("Use {{code}} by {{end_day}}.");
    await expect(
      page.getByRole("group", { name: "Values" }).getByRole("textbox"),
    ).toHaveCount(2);
    await page.getByLabel("{{code}}").fill("XMAS");
    await page.getByLabel("{{end_day}}").fill("Friday");

    await page.getByRole("radio", { name: "Schedule" }).check();
    await page.getByLabel("Send at").fill("2027-01-20T09:00");
    await page.getByRole("button", { name: "Schedule", exact: true }).click();
    await expect(
      page.getByText("A send can be scheduled at most 30 days ahead."),
    ).toBeVisible();
    await page.getByLabel("Send at").fill("2026-12-11T09:00");
    await page.getByRole("button", { name: "Schedule", exact: true }).click();
    await expect(page.getByText("Pick a time in the future.")).toBeVisible();

    await page.getByLabel("Send at").fill("2026-12-12T09:00");
    await page.getByRole("button", { name: "Schedule", exact: true }).click();
    const confirm = page.getByRole("dialog", { name: "Schedule this email?" });
    await expect(confirm).toContainText(
      "the users subscribed to Product news at that time: 3 subscribers as counted now, so the number may change by then.",
    );
    await confirm.getByRole("button", { name: "Schedule email" }).click();
    expect(api.sent("POST /v1/email/sends")[0]!.body).toEqual({
      topic: "news",
      subject: "Sale ends {{end_day}}",
      text: "Use {{code}} by {{end_day}}.",
      variables: { code: "XMAS", end_day: "Friday" },
      send_at: "2026-12-12T08:00:00.000Z",
    });
  });

  test("puts the server's variable refusal beside the values", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/auth/users", ok(apiPage([sampleUser])));
    api.set(
      "POST /v1/email/sends",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "variables",
            code: "missing_variable",
            detail: "Give a value for {{coupon}}.",
          },
        ],
      }),
    );
    await open(page, sendPath);
    await page.getByLabel("Find users by email").fill("grace");
    await page.getByRole("checkbox", { name: sampleUser.email! }).check();
    await page.getByLabel("Subject").fill("Hello");
    await page.getByLabel("Text", { exact: true }).fill("Use {{coupon}}");
    await page.getByLabel("{{coupon}}").fill("A");
    await page.getByRole("button", { name: "Send", exact: true }).click();
    await page
      .getByRole("dialog", { name: "Send this email?" })
      .getByRole("button", { name: "Send email" })
      .click();
    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "Give a value for {{coupon}}." }),
    ).toBeVisible();
    await expect(page.getByLabel("{{coupon}}")).toBeFocused();
  });

  test("cancels a scheduled send after a confirm, and View log opens its emails", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set(
      "GET /v1/email/sends",
      ok(apiPage([scheduled, userSend])),
      ok(apiPage([canceled, userSend])),
    );
    api.set(`POST /v1/email/sends/${scheduled.id}/cancel`, ok(canceled));
    await open(page, sendPath);
    const sends = region(page, "Recent sends");
    const row = sends.getByRole("row", { name: /This week at/ });
    await expect(row).toContainText("Scheduled");
    await expect(row).toContainText("in 22 hours");
    await expect(row).toContainText("Template weekly_digest");

    const cancel = row.getByRole("button", {
      name: "Cancel This week at {{app_name}}",
    });
    await cancel.click();
    const confirm = page.getByRole("dialog", { name: "Cancel this send?" });
    await expect(confirm).toContainText("does not go out on Dec 12, 09:00");
    await confirm.getByRole("button", { name: "Keep it" }).click();
    await expect(cancel).toBeFocused();
    expect(
      api.sent(`POST /v1/email/sends/${scheduled.id}/cancel`),
    ).toHaveLength(0);

    await cancel.click();
    await confirm.getByRole("button", { name: "Cancel send" }).click();
    await expect(row).toContainText("Canceled");
    await expect(row.getByRole("button", { name: /^Cancel/ })).toHaveCount(0);
    expect(
      api.sent(`POST /v1/email/sends/${scheduled.id}/cancel`),
    ).toHaveLength(1);

    api.set(`GET /v1/email/sends/${userSend.id}`, ok(userSend));
    api.set("GET /v1/email/messages", ok(apiPage([sentEmail])));
    await sends
      .getByRole("row", { name: /Order \{\{order_id\}\}/ })
      .getByRole("link", { name: /View log/ })
      .click();
    await expect(page).toHaveURL(
      new RegExp(
        `/project/email/log/\\?project=${projectId}&send_id=${userSend.id}`,
      ),
    );
    await expect(page).toHaveTitle("Email log · Orvano");
    await expect(
      page.getByText("Only the emails of the send Order {{order_id}} shipped"),
    ).toBeVisible();
    expect(
      api
        .sent("GET /v1/email/messages")
        .some((r) => r.search.includes(`send_id=${userSend.id}`)),
    ).toBe(true);
    await page.getByRole("button", { name: "Clear send" }).click();
    await expect(page).not.toHaveURL(/send_id=/);
  });
});

test.describe("email page, Log (spec 0056, AC-20)", () => {
  test("lists each email with what it was, filters by status, source and user, and loads more", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/email/messages",
      ok(apiPage([sentEmail, failedEmail], "c2")),
    );
    api.set(
      "GET /v1/email/messages?limit=25&cursor=c2",
      ok(
        apiPage([
          {
            ...failedEmail,
            id: "eml_01jf8k2m4q0000000000000009",
            to: "older@users.example.com",
          },
        ]),
      ),
    );
    api.set(`GET /v1/email/sends/${userSend.id}`, ok(userSend));
    api.set("GET /v1/auth/users", ok(apiPage([sampleUser])));
    await open(page, logPath);
    const log = region(page, "Log");
    const sent = log.getByRole("row", { name: new RegExp(sampleUser.email!) });
    await expect(sent).toContainText("Order {{order_id}} shipped");
    await expect(sent).toContainText("Sent");
    const failed = log.getByRole("row", { name: /linus@/ });
    await expect(failed).toContainText("Verification");
    await expect(failed).toContainText("Failed");
    await expect(log.getByText("550 5.1.1 mailbox unavailable")).toBeVisible();

    await log.getByRole("button", { name: "Load more" }).click();
    await expect(log.getByText("older@users.example.com")).toBeVisible();

    await page.getByRole("combobox", { name: "Status" }).click();
    await page.getByRole("option", { name: "Failed" }).click();
    await expect(page).toHaveURL(/status=failed/);
    await page.getByRole("combobox", { name: "Source" }).click();
    await page.getByRole("option", { name: "Sends" }).click();
    await expect(page).toHaveURL(/source=send/);
    await page.getByLabel("User").fill("grace");
    await page.getByRole("button", { name: sampleUser.email! }).click();
    await expect(page).toHaveURL(new RegExp(`user_id=${sampleUser.id}`));
    await expect(
      page.getByText(`Only emails to ${sampleUser.email}`),
    ).toBeVisible();
    const last = api.sent("GET /v1/email/messages").at(-1)!;
    expect(last.search).toContain("status=failed");
    expect(last.search).toContain("source=send");
    expect(last.search).toContain(`user_id=${sampleUser.id}`);

    await page.getByRole("button", { name: "Clear user" }).click();
    await expect(page).not.toHaveURL(/user_id=/);
    await expect(page.getByLabel("User")).toBeVisible();
  });

  test("drops a filter it cannot use from the address and says so", async ({
    page,
    api,
  }) => {
    await open(page, `${logPath}&status=bogus`);
    await expect(
      page.getByText(
        "The page address had a filter the log cannot use (status)",
      ),
    ).toBeVisible();
    expect(
      api
        .sent("GET /v1/email/messages")
        .every((r) => !r.search.includes("status=")),
    ).toBe(true);
    await expect(page.getByText("No email yet.")).toBeVisible();
  });

  test("drops a user or send ID that is not one, and keeps the filters it can use", async ({
    page,
    api,
  }) => {
    await open(
      page,
      `${logPath}&status=failed&user_id=usr_nope&send_id=snd_${"0".repeat(26)}x`,
    );
    await expect(
      page.getByText(
        "The page address had a filter the log cannot use (user_id, send_id)",
      ),
    ).toBeVisible();
    const sent = api.sent("GET /v1/email/messages");
    expect(sent.length).toBeGreaterThan(0);
    for (const request of sent) {
      expect(request.search).toContain("status=failed");
      expect(request.search).not.toContain("user_id=");
      expect(request.search).not.toContain("send_id=");
    }
  });
});

test.describe("email preview subject (spec 0056, AC-8)", () => {
  test("a value with a control character or a line separator shows on one line in the subject, as it is sent", async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set("GET /v1/email/templates/order_shipped", ok(shipped));
    await open(page, editorPath("order_shipped"));
    await page.getByLabel("{{order_id}}").fill("A-1");
    await page
      .getByLabel("{{order_id}}")
      .evaluate((input: HTMLInputElement) => {
        // A text input strips line breaks itself, so send a tab and a line separator, which it keeps.
        const setter = Object.getOwnPropertyDescriptor(
          HTMLInputElement.prototype,
          "value",
        )!.set!;
        setter.call(
          input,
          "A-1\tBcc: x@example.com" + String.fromCharCode(0x2028) + "B",
        );
        input.dispatchEvent(new Event("input", { bubbles: true }));
      });
    const preview = page.getByRole("region", { name: "Preview" });
    await expect(
      preview.getByRole("definition").filter({ hasText: "Order" }),
    ).toHaveText("Order A-1 Bcc: x@example.com B shipped");
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds nothing on Templates, the editor, Send with a template and a schedule, and Log in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    asRole(api, "developer");
    api.set(
      "GET /v1/email/templates",
      ok(apiPage([summary(shipped), summary(digest)])),
    );
    api.set("GET /v1/email/templates/order_shipped", ok(shipped));
    api.set("GET /v1/email/sends", ok(apiPage([scheduled, canceled])));
    api.set(
      "GET /v1/email/messages",
      ok(apiPage([sentEmail, failedEmail], "c2")),
    );
    api.set(`GET /v1/email/sends/${userSend.id}`, ok(userSend));
    api.set("GET /v1/auth/users", ok(apiPage([sampleUser])));
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });

    await open(page, templatesPath);
    await expect(
      region(page, "Templates").getByRole("row", { name: /order_shipped/ }),
    ).toBeVisible();
    await axe(page);
    await page.getByRole("button", { name: "New template" }).click();
    await expect(
      page.getByRole("dialog", { name: "New template" }),
    ).toBeVisible();
    await axe(page);
    await page.getByRole("button", { name: "Cancel" }).click();

    await open(page, editorPath("order_shipped"));
    await page.getByLabel("{{order_id}}").fill("A-1");
    await page.getByLabel("Subject").fill("Order {{OrderId}}");
    await expect(page.getByText("Not a variable")).toBeVisible();
    await axe(page);
    await page.getByRole("button", { name: "Delete" }).click();
    await expect(
      page.getByRole("dialog", { name: /Delete the order_shipped/ }),
    ).toBeVisible();
    await axe(page);
    await page.getByRole("button", { name: "Cancel" }).click();

    await open(page, sendPath);
    await page.getByRole("radio", { name: "Use a template" }).check();
    await page.getByRole("combobox", { name: "Template" }).click();
    await page
      .getByRole("option", { name: "Order shipped (order_shipped)" })
      .click();
    await page.getByRole("radio", { name: "Schedule" }).check();
    await expect(page.getByLabel("{{carrier}}")).toBeVisible();
    await expect(
      region(page, "Recent sends").getByRole("row", {
        name: /weekly_digest Canceled/,
      }),
    ).toBeVisible();
    await axe(page);
    await region(page, "Recent sends")
      .getByRole("button", { name: /^Cancel/ })
      .first()
      .click();
    await expect(
      page.getByRole("dialog", { name: "Cancel this send?" }),
    ).toBeVisible();
    await axe(page);
    await page.getByRole("button", { name: "Keep it" }).click();

    await open(page, logPath);
    await expect(
      region(page, "Log").getByText("550 5.1.1 mailbox unavailable"),
    ).toBeVisible();
    await page.getByLabel("User").fill("grace");
    await expect(
      page.getByRole("button", { name: sampleUser.email! }),
    ).toBeVisible();
    await axe(page);
  });
}
