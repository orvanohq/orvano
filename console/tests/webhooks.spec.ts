import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";

import type {
  Webhook,
  WebhookMessage,
  WebhookMessageDetail,
  WebhookWithSecret,
} from "@orvano/management";

import {
  expect,
  type ApiMock,
  page as apiPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const webhooksPath = projectPath("/project/webhooks/");

const orders: Webhook = {
  id: "whk_01jf8k2m4q0000000000000001",
  url: "https://api.example.com/orvano",
  events: ["db.row.created", "db.default.posts.*"],
  description: "Orders",
  enabled: true,
  disabled_reason: null,
  failing_since: null,
  secret_rotated_at: null,
  previous_secret_expires_at: null,
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
  last_delivery: {
    id: "msg_01jf8k2m4q0000000000000001",
    event_type: "db.row.created",
    status: "failed",
    response_status: 500,
    error: "http_status",
    created_at: "2026-12-10T12:01:00.000000Z",
    completed_at: "2026-12-10T12:01:01.000000Z",
    attempt_count: 8,
    next_attempt_at: null,
  },
};

const paused: Webhook = {
  ...orders,
  id: "whk_01jf8k2m4q0000000000000002",
  url: "https://hooks.example.com/paused",
  events: ["*"],
  description: null,
  enabled: false,
  last_delivery: null,
};

const secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";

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

function section(page: Page) {
  return page.getByRole("region", { name: "Endpoints", exact: true });
}

test.describe("webhooks page (spec 0057, AC-23)", () => {
  test("replaces the stub and lists URL, patterns, on or off and the last delivery in words", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders, paused])));
    await page.goto(webhooksPath);
    await hydrated(page);
    await expect(page).toHaveTitle("Webhooks · Orvano");
    await expect(page.getByText("isn't built yet")).toHaveCount(0);
    const first = section(page).getByRole("row", { name: /api\.example\.com/ });
    await expect(first).toContainText("db.row.created, db.default.posts.*");
    await expect(first).toContainText("On");
    await expect(first).toContainText("Failed (500): Error status");
    const second = section(page).getByRole("row", { name: /paused/ });
    await expect(second).toContainText("Off");
    await expect(second).toContainText("None yet");
    expect(api.sent("GET /v1/webhooks")[0]!.headers["orvano-project"]).toBe(
      sampleProject.id,
    );
  });

  test("an empty project says so", async ({ page }) => {
    await page.goto(webhooksPath);
    await hydrated(page);
    await expect(section(page).getByText("No webhooks yet")).toBeVisible();
  });

  test("creates with picked types and free patterns, then shows the secret once until Done", async ({
    page,
    api,
  }) => {
    const made: WebhookWithSecret = {
      ...paused,
      url: "https://api.example.com/new",
      events: ["user.created", "db.default.posts.*"],
      enabled: true,
      secret,
    };
    api.set("POST /v1/webhooks", ok(made, 201));
    api.set(
      "GET /v1/webhooks",
      ok(apiPage([])),
      ok(apiPage([{ ...made, secret: undefined } as unknown as Webhook])),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Add webhook" }).click();
    const dialog = page.getByRole("dialog", { name: "Add webhook" });

    await dialog.getByRole("button", { name: "Add webhook" }).click();
    await expect(
      dialog.getByText("Enter the URL Orvano posts to."),
    ).toBeVisible();
    await expect(
      dialog.getByText("Pick at least one event, or enter a pattern."),
    ).toBeVisible();
    expect(api.sent("POST /v1/webhooks")).toHaveLength(0);

    await dialog.getByLabel("URL").fill("https://api.example.com/new");
    await dialog.getByRole("checkbox", { name: "user.created" }).check();
    await dialog
      .getByLabel("More patterns (optional)")
      .fill("db.default.posts.*\n");
    await dialog.getByRole("button", { name: "Add webhook" }).click();

    const reveal = page.getByRole("dialog", {
      name: "Your webhook's signing secret",
    });
    await expect(reveal.getByLabel("Signing secret")).toHaveValue(secret);
    expect(api.sent("POST /v1/webhooks")[0]!.body).toEqual({
      url: "https://api.example.com/new",
      events: ["user.created", "db.default.posts.*"],
    });
    await page.keyboard.press("Escape");
    await expect(reveal).toBeVisible();
    await reveal.getByRole("button", { name: "Done" }).click();
    await expect(reveal).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: "Add webhook" }),
    ).toBeFocused();
    await expect(
      section(page).getByRole("row", { name: /api\.example\.com\/new/ }),
    ).toBeVisible();
  });

  test("a refused address lands on the URL field", async ({ page, api }) => {
    api.set(
      "POST /v1/webhooks",
      problem(
        422,
        "webhook.url_not_allowed",
        "Webhooks reach only public addresses.",
        {
          hint: "An operator can allow a private range.",
        },
      ),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Add webhook" }).click();
    const dialog = page.getByRole("dialog", { name: "Add webhook" });
    await dialog.getByLabel("URL").fill("https://10.0.0.1/hook");
    await dialog.getByRole("checkbox", { name: "user.created" }).check();
    await dialog.getByRole("button", { name: "Add webhook" }).click();
    await expect(
      dialog.getByText("Webhooks reach only public addresses."),
    ).toBeVisible();
    await expect(dialog.getByLabel("URL")).toHaveAttribute(
      "aria-invalid",
      "true",
    );
    await expect(dialog.getByLabel("URL")).toBeFocused();
  });

  test("edit sends only what changed, and turning off is one field", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders])));
    api.set(
      `PATCH /v1/webhooks/${orders.id}`,
      ok({ ...orders, enabled: false }),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await page.getByRole("button", { name: `Edit ${orders.url}` }).click();
    const dialog = page.getByRole("dialog", { name: "Edit webhook" });
    await expect(
      dialog.getByRole("checkbox", { name: "db.row.created" }),
    ).toBeChecked();
    await expect(dialog.getByLabel("More patterns (optional)")).toHaveValue(
      "db.default.posts.*",
    );
    await dialog.getByRole("checkbox", { name: "On" }).uncheck();
    await dialog.getByLabel("Description (optional)").fill("");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toHaveCount(0);
    expect(api.sent(`PATCH /v1/webhooks/${orders.id}`)[0]!.body).toEqual({
      description: null,
      enabled: false,
    });
    await expect(
      page.getByRole("button", { name: `Edit ${orders.url}` }),
    ).toBeFocused();
  });

  test("rotates with a grace choice and shows the new secret once", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders])));
    api.set(
      `POST /v1/webhooks/${orders.id}/rotate_secret`,
      ok({ ...orders, secret }),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await page
      .getByRole("button", { name: `Rotate the secret of ${orders.url}` })
      .click();
    const dialog = page.getByRole("dialog", {
      name: "Rotate the signing secret?",
    });
    await expect(dialog.getByRole("radio", { name: "24 hours" })).toBeChecked();
    await dialog
      .getByRole("radio", { name: "None, stop the old secret now" })
      .check();
    await dialog.getByRole("button", { name: "Rotate secret" }).click();
    const reveal = page.getByRole("dialog", {
      name: "Your new signing secret",
    });
    await expect(reveal.getByLabel("Signing secret")).toHaveValue(secret);
    expect(
      api.sent(`POST /v1/webhooks/${orders.id}/rotate_secret`)[0]!.body,
    ).toEqual({ grace_seconds: 0 });
    await reveal.getByRole("button", { name: "Done" }).click();
    await expect(reveal).toHaveCount(0);
  });

  test("delete names the URL in its confirm", async ({ page, api }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders])), ok(apiPage([])));
    api.set(`DELETE /v1/webhooks/${orders.id}`, {
      status: 204,
      body: undefined,
    });
    await page.goto(webhooksPath);
    await hydrated(page);
    await page.getByRole("button", { name: `Delete ${orders.url}` }).click();
    const dialog = page.getByRole("dialog", { name: "Delete this webhook?" });
    await expect(dialog).toContainText(orders.url);
    await dialog.getByRole("button", { name: "Delete webhook" }).click();
    await expect(section(page).getByText("No webhooks yet")).toBeVisible();
    expect(api.sent(`DELETE /v1/webhooks/${orders.id}`)).toHaveLength(1);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds nothing on the list and every dialog in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/webhooks", ok(apiPage([orders, paused])));
      api.set("POST /v1/webhooks", ok({ ...paused, secret }, 201));
      api.set(
        `POST /v1/webhooks/${orders.id}/rotate_secret`,
        ok({ ...orders, secret }),
      );
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(webhooksPath);
      await hydrated(page);
      await expect(
        section(page).getByRole("row", { name: /paused/ }),
      ).toBeVisible();
      await axe(page);

      await page.getByRole("button", { name: "Add webhook" }).click();
      const add = page.getByRole("dialog", { name: "Add webhook" });
      await add.getByRole("button", { name: "Add webhook" }).click();
      await expect(
        add.getByText("Enter the URL Orvano posts to."),
      ).toBeVisible();
      await axe(page);
      await add.getByLabel("URL").fill("https://hooks.example.com/paused");
      await add.getByLabel("More patterns (optional)").fill("*");
      await add.getByRole("button", { name: "Add webhook" }).click();
      await expect(
        page.getByRole("dialog", { name: "Your webhook's signing secret" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Done" }).click();

      await page.getByRole("button", { name: `Edit ${orders.url}` }).click();
      await expect(
        page.getByRole("dialog", { name: "Edit webhook" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Cancel" }).click();

      await page
        .getByRole("button", { name: `Rotate the secret of ${orders.url}` })
        .click();
      await expect(
        page.getByRole("dialog", { name: "Rotate the signing secret?" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Rotate secret" }).click();
      await expect(
        page.getByRole("dialog", { name: "Your new signing secret" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Done" }).click();

      await page.getByRole("button", { name: `Delete ${orders.url}` }).click();
      await expect(
        page.getByRole("dialog", { name: "Delete this webhook?" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Cancel" }).click();
    });

    test(`a viewer reads the list with no controls, and axe finds nothing in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      asRole(api, "viewer");
      api.set("GET /v1/webhooks", ok(apiPage([orders])));
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(webhooksPath);
      await hydrated(page);
      await expect(
        page.getByText(
          "Developers and admins can add, change and delete webhooks.",
        ),
      ).toBeVisible();
      await expect(
        section(page).getByRole("row", { name: /api\.example/ }),
      ).toBeVisible();
      await expect(
        page.getByRole("button", { name: "Add webhook" }),
      ).toHaveCount(0);
      await expect(page.getByRole("button", { name: /^Edit / })).toHaveCount(0);
      await expect(page.getByRole("button", { name: /^Delete / })).toHaveCount(
        0,
      );
      await axe(page);
    });
  }
});

const failing: Webhook = {
  ...orders,
  id: "whk_01jf8k2m4q0000000000000003",
  url: "https://hooks.example.com/broken",
  enabled: false,
  disabled_reason: "failing",
  failing_since: "2026-12-04T08:00:00.000000Z",
};

const failedMessage: WebhookMessage = {
  id: "msg_01jf8k2m4q0000000000000010",
  webhook_id: orders.id,
  event_id: "evt_01jf8k2m4q0000000000000010",
  event_type: "db.row.created",
  test: false,
  status: "failed",
  attempt_count: 8,
  next_attempt_at: null,
  response_status: 500,
  error: "http_status",
  duration_ms: 120,
  created_at: "2026-12-10T12:01:00.000000Z",
  completed_at: "2026-12-11T09:00:00.000000Z",
};

const retryingMessage: WebhookMessage = {
  ...failedMessage,
  id: "msg_01jf8k2m4q0000000000000011",
  status: "retrying",
  attempt_count: 2,
  next_attempt_at: "2026-12-10T12:07:00.000000Z",
  completed_at: null,
};

const failedDetail: WebhookMessageDetail = {
  ...failedMessage,
  body: '{"id":"evt_01jf8k2m4q0000000000000010","type":"db.row.created"}',
  attempts: [
    {
      number: 1,
      trigger: "first",
      started_at: "2026-12-10T12:01:00.000000Z",
      duration_ms: 120,
      status: "failed",
      response_status: 500,
      error: "http_status",
      request_method: "POST",
      request_url: "https://api.example.com/orvano?redacted",
      request_headers: [
        { name: "webhook-id", value: failedMessage.id },
        { name: "webhook-signature", value: "v1,[redacted]" },
      ],
      response_headers: [{ name: "set-cookie", value: "[redacted]" }],
      response_body: "upstream broke",
      response_truncated: false,
      response_withheld: false,
    },
  ],
};

const deliveriesPath = `${webhooksPath}&webhook=${orders.id}`;
const messagesKey = `GET /v1/webhooks/${orders.id}/messages`;
const detailKey = `GET /v1/webhooks/${orders.id}/messages/${failedMessage.id}`;

function deliveries(page: Page) {
  return page.getByRole("region", { name: "Deliveries", exact: true });
}

function answerDeliveries(api: ApiMock) {
  api.set(`GET /v1/webhooks/${orders.id}`, ok(orders));
  api.set(messagesKey, ok(apiPage([retryingMessage, failedMessage])));
  api.set(detailKey, ok(failedDetail));
}

test.describe("webhook deliveries (spec 0058, AC-18)", () => {
  test("the list links each endpoint to its deliveries and an endpoint that turned itself off shows a banner with Turn on", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders, failing])));
    api.set(
      `PATCH /v1/webhooks/${failing.id}`,
      ok({
        ...failing,
        enabled: true,
        disabled_reason: null,
        failing_since: null,
      }),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await expect(
      section(page).getByRole("row", { name: /broken/ }),
    ).toContainText("Off, kept failing");
    await expect(
      page.getByText("https://hooks.example.com/broken turned itself off"),
    ).toBeVisible();
    await page
      .getByRole("button", { name: "Turn on https://hooks.example.com/broken" })
      .click();
    await expect
      .poll(() => api.sent(`PATCH /v1/webhooks/${failing.id}`).length)
      .toBe(1);
    expect(api.sent(`PATCH /v1/webhooks/${failing.id}`)[0]!.body).toEqual({
      enabled: true,
    });
    await expect(
      section(page).getByRole("link", { name: `Deliveries of ${orders.url}` }),
    ).toHaveAttribute("href", /webhook=whk_01jf8k2m4q0000000000000001/);
  });

  test("lists messages in words, filters by status in the address and opens a message with every try", async ({
    page,
    api,
  }) => {
    answerDeliveries(api);
    await page.goto(deliveriesPath);
    await hydrated(page);
    const view = deliveries(page);
    await expect(
      view.getByRole("row", { name: /Waiting to retry/ }),
    ).toContainText("Next try");
    await expect(
      view.getByRole("row", { name: /^.*Failed: Error status \(500\)/ }),
    ).toBeVisible();

    await view.getByLabel("Status").click();
    await page.getByRole("option", { name: "Failed" }).click();
    await expect(page).toHaveURL(/status=failed/);
    await expect
      .poll(() =>
        api.sent(messagesKey).some((r) => r.search.includes("status=failed")),
      )
      .toBe(true);

    await view
      .getByRole("button", { name: /^Details of the db\.row\.created message/ })
      .last()
      .click();
    const sheet = page.getByRole("dialog", { name: "Message" });
    await expect(sheet.getByLabel("Body sent")).toContainText(
      '"type": "db.row.created"',
    );
    await sheet.getByText("Request").click();
    await expect(sheet).toContainText(
      "POST https://api.example.com/orvano?redacted",
    );
    await expect(sheet).toContainText("v1,[redacted]");
    await sheet.getByText("Response").click();
    await expect(sheet).toContainText("upstream broke");
    await expect(sheet).toContainText("set-cookie");
  });

  test("replays a final message from its panel and recovers failures from a picked time", async ({
    page,
    api,
  }) => {
    answerDeliveries(api);
    api.set(
      `POST /v1/webhooks/${orders.id}/messages/${failedMessage.id}/replay`,
      ok({ ...failedMessage, status: "pending", completed_at: null }),
    );
    api.set(
      `POST /v1/webhooks/${orders.id}/recover`,
      ok({ replayed: 3, skipped: 0 }),
    );
    await page.goto(deliveriesPath);
    await hydrated(page);
    const view = deliveries(page);
    await view
      .getByRole("button", { name: /^Details of the db\.row\.created message/ })
      .last()
      .click();
    const sheet = page.getByRole("dialog", { name: "Message" });
    await sheet.getByRole("button", { name: "Replay" }).click();
    await expect
      .poll(
        () =>
          api.sent(
            `POST /v1/webhooks/${orders.id}/messages/${failedMessage.id}/replay`,
          ).length,
      )
      .toBe(1);
    await page.keyboard.press("Escape");

    await view.getByRole("button", { name: "Recover failed" }).click();
    const dialog = page.getByRole("dialog", {
      name: "Recover failed messages?",
    });
    await dialog.getByLabel("The last 24 hours").check();
    await dialog.getByRole("button", { name: "Recover" }).click();
    await expect(
      view
        .getByRole("status")
        .filter({ hasText: "Sending 3 failed messages again." }),
    ).toBeVisible();
    const sent = api.sent(`POST /v1/webhooks/${orders.id}/recover`)[0]!
      .body as { since: string };
    const hours = (Date.now() - Date.parse(sent.since)) / 3_600_000;
    expect(hours).toBeGreaterThan(23.9);
    expect(hours).toBeLessThan(24.1);
  });

  test("a test event opens its panel and follows the message until it ends", async ({
    page,
    api,
  }) => {
    answerDeliveries(api);
    const testMessage: WebhookMessage = {
      ...failedMessage,
      id: "msg_01jf8k2m4q0000000000000012",
      event_type: "webhook.test",
      test: true,
      status: "pending",
      attempt_count: 0,
      response_status: null,
      error: null,
      completed_at: null,
    };
    const testKey = `GET /v1/webhooks/${orders.id}/messages/${testMessage.id}`;
    api.set(`POST /v1/webhooks/${orders.id}/send_test`, ok(testMessage));
    api.set(testKey, ok({ ...testMessage, body: "{}", attempts: [] }));
    await page.goto(deliveriesPath);
    await hydrated(page);
    await deliveries(page)
      .getByRole("button", { name: "Send test event" })
      .click();
    const sheet = page.getByRole("dialog", { name: "Message" });
    await expect(sheet).toContainText(
      "This panel follows the message until it ends.",
    );
    api.set(
      testKey,
      ok({
        ...testMessage,
        status: "succeeded",
        attempt_count: 1,
        response_status: 200,
        completed_at: "2026-12-10T12:01:01.000000Z",
        body: "{}",
        attempts: [
          {
            ...failedDetail.attempts[0]!,
            status: "succeeded",
            response_status: 200,
            error: null,
          },
        ],
      }),
    );
    await expect(sheet.getByRole("status").first()).toContainText(
      "Succeeded (200)",
      {
        timeout: 10_000,
      },
    );
    await expect(sheet).not.toContainText("This panel follows the message");
  });

  test("a refused replay shows the server's words", async ({ page, api }) => {
    answerDeliveries(api);
    api.set(
      `POST /v1/webhooks/${orders.id}/messages/${failedMessage.id}/replay`,
      problem(
        409,
        "webhook_message.attempt_limit",
        "This message was tried 20 times.",
        {
          hint: "Look at the endpoint first.",
        },
      ),
    );
    await page.goto(deliveriesPath);
    await hydrated(page);
    await deliveries(page)
      .getByRole("button", { name: /^Details of the db\.row\.created message/ })
      .last()
      .click();
    const sheet = page.getByRole("dialog", { name: "Message" });
    await sheet.getByRole("button", { name: "Replay" }).click();
    await expect(sheet.getByRole("alert")).toContainText(
      "This message was tried 20 times.",
    );
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds nothing on the deliveries, the panel, Recover and the off banner in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      answerDeliveries(api);
      api.set("GET /v1/webhooks", ok(apiPage([failing])));
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(webhooksPath);
      await hydrated(page);
      await expect(page.getByText("turned itself off")).toBeVisible();
      await axe(page);

      await page.goto(deliveriesPath);
      await hydrated(page);
      await expect(
        deliveries(page).getByRole("row", { name: /Waiting to retry/ }),
      ).toBeVisible();
      await axe(page);
      await deliveries(page)
        .getByRole("button", {
          name: /^Details of the db\.row\.created message/,
        })
        .last()
        .click();
      const sheet = page.getByRole("dialog", { name: "Message" });
      await sheet.getByText("Request").click();
      await sheet.getByText("Response").click();
      await expect(sheet).toContainText("upstream broke");
      await axe(page);
      await page.keyboard.press("Escape");
      await deliveries(page)
        .getByRole("button", { name: "Recover failed" })
        .click();
      await expect(
        page.getByRole("dialog", { name: "Recover failed messages?" }),
      ).toBeVisible();
      await axe(page);
    });

    test(`a viewer reads deliveries with no actions, and axe finds nothing in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      asRole(api, "viewer");
      answerDeliveries(api);
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(deliveriesPath);
      await hydrated(page);
      await expect(
        page.getByText(
          "Developers and admins can replay messages, recover failures and send test events.",
        ),
      ).toBeVisible();
      await expect(
        page.getByRole("button", { name: "Send test event" }),
      ).toHaveCount(0);
      await expect(
        page.getByRole("button", { name: "Recover failed" }),
      ).toHaveCount(0);
      await deliveries(page)
        .getByRole("button", {
          name: /^Details of the db\.row\.created message/,
        })
        .last()
        .click();
      const sheet = page.getByRole("dialog", { name: "Message" });
      await expect(sheet.getByLabel("Body sent")).toBeVisible();
      await expect(sheet.getByRole("button", { name: "Replay" })).toHaveCount(
        0,
      );
      await axe(page);
    });
  }
});
