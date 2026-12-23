import type { Locator, Page } from "@playwright/test";

import type { PageKey } from "../src/router/pages";
import { AxeBuilder } from "./axe";
import {
  adminMember,
  type ApiMock,
  expect,
  page as listPage,
  problem,
  sampleProject,
  test,
} from "./fixtures";
import { build, buildId, deployment } from "./functions";
import { hydrated, projectPath } from "./helpers";
import { orders } from "./palette";
import { openAs, visits } from "./walk";

/**
 * Where keyboard focus goes, and what a screen reader hears (spec 0098, AC-11, AC-12, AC-13): a dialog gives focus back
 * to what opened it, a change that takes its own button away leaves focus near by and never on the empty page, and
 * every completed change is announced.
 */

const none = { status: 200, body: listPage([]) };
const deleted = { status: 204, body: null };

async function visit(page: Page, api: ApiMock, key: PageKey) {
  openAs(api, key, "admin");
  await page.goto(visits[key].url);
  await hydrated(page);
}

/** Presses a control as a keyboard does. Its press is retried until `opens` shows: a list may still be drawing. */
async function press(control: Locator) {
  await control.focus();
  await expect(control).toBeFocused();
  await control.press("Enter");
}

/** Radix ignores an Escape in the first moments after a dialog opens, so the press repeats until it is gone. */
async function escape(page: Page, dialog: Locator) {
  await expect(async () => {
    await page.keyboard.press("Escape");
    await expect(dialog).toBeHidden({ timeout: 500 });
  }).toPass();
}

const said = (page: Page) => page.locator("#palette-announcer");

/** What has focus: its tag, or "body" when focus was lost. */
const focused = (page: Page) =>
  page.evaluate(
    () => document.activeElement?.tagName.toLowerCase() ?? "nothing",
  );

async function keepsFocus(page: Page) {
  // The way back runs after the dialog's own timers: it must hold, not only pass through.
  await expect.poll(() => focused(page)).not.toMatch(/^(body|nothing)$/);
  await page.waitForTimeout(100);
  // The row may only now be leaving: lost focus stays lost, so a second look tells the two apart.
  await expect.poll(() => focused(page)).not.toMatch(/^(body|nothing)$/);
}

test.describe("a dialog gives focus back to what opened it", () => {
  const dialogs: [
    page: PageKey,
    opener: string | RegExp,
    dialog: string | RegExp,
    how?: { item?: string; at?: string },
  ][] = [
    ["projects", "New project", /project/i],
    ["members", "Invite member", "Invite member"],
    ["members", "Remove Grace Hopper", /Remove Grace Hopper/],
    ["settingsPlatforms", "Add platform", "Add platform"],
    ["settingsPlatforms", "Edit Web app", "Edit platform"],
    ["settingsPlatforms", "Remove Web app", /Web app/],
    ["settingsApiKeys", "Create API key", "Create API key"],
    ["settingsApiKeys", "Rename Backend", /Rename/],
    ["settingsApiKeys", "Roll Backend", "Roll Backend?"],
    ["settingsAgentTokens", "Issue agent token", /agent token/i],
    ["settingsSigningKeys", "Rotate key", /Rotate/],
    ["settingsDelete", "Delete project", /Delete/],
    ["realtime", "Add rule", "Add room rule"],
    ["realtime", "Edit chat", "Edit chat"],
    ["realtime", "Delete chat", /chat/],
    ["storage", "Actions for cat.png", /cat\.png/, { item: "Delete" }],
    ["storageSettings", "Delete bucket", /Delete photos/],
    ["databases", "Create database", "Create database"],
    ["databases", "Delete database analytics", /analytics/],
    ["database", "Table actions", "Rename recipes", { item: "Rename table" }],
    ["databaseIndexes", "Add index", "Add index on recipes"],
    ["databaseSchema", "Add column", /Add column/],
    ["databaseBackups", /^Restore the rows/, /^Restore/],
    ["emailTemplates", "New template", "New template"],
    ["emailTopics", "New topic", "New topic"],
    ["emailTopics", "Edit news", /^Edit/],
    ["emailTopics", "Delete news", "Delete the news topic?"],
    ["webhooks", "Add webhook", "Add webhook"],
    [
      "functions",
      "New function",
      "New function",
      { at: "/project/functions/" },
    ],
    ["functionTriggers", "Add trigger", "Add trigger"],
    [
      "functionTriggers",
      "Delete trigger: Welcome new users",
      "Delete this trigger?",
    ],
    ["functionSecrets", "Add secret", "Add secret"],
    ["functionGitHub", "Remove link", "Remove the GitHub link?"],
    ["sites", "New site", "New site", { at: "/project/sites/" }],
    ["siteGitHub", "Remove link", "Remove the GitHub link?"],
    ["siteDomains", "Add domain", "Add domain"],
  ];

  for (const [key, opener, name, { item, at } = {}] of dialogs) {
    test(`${key}: ${opener}${item ? `, ${item}` : ""}`, async ({
      page,
      api,
    }) => {
      openAs(api, key, "admin");
      await page.goto(at ? projectPath(at) : visits[key].url);
      await hydrated(page);
      const button = page
        .getByRole("main")
        .getByRole("button", { name: opener, exact: true })
        .first();
      await press(button);
      if (item) {
        await page
          .getByRole("menuitem", { name: item, exact: true })
          .press("Enter");
      }
      const dialog = page.getByRole("dialog", { name });
      await expect(dialog).toBeVisible();
      const { violations } = await new AxeBuilder({ page })
        .include("[role=dialog]")
        .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
        .analyze();
      expect(violations.map((v) => [v.id, v.nodes[0]?.target])).toEqual([]);
      await escape(page, dialog);
      await expect(button).toBeFocused();
    });
  }
});

test.describe("a delete that takes its row away says so and keeps focus near by", () => {
  const rows: {
    page: PageKey;
    button: string;
    confirm: string;
    typed?: string;
    call: string;
    list: string;
    says: string | RegExp;
  }[] = [
    {
      page: "members",
      button: "Remove Grace Hopper",
      confirm: "Remove",
      call: "DELETE /v1/members/mem_01jf8k2m4q0000000000000001",
      list: "GET /v1/members",
      says: "Member removed.",
    },
    {
      page: "settingsPlatforms",
      button: "Remove Web app",
      confirm: "Remove",
      call: "DELETE /v1/platforms/plt_01jf8k2m4q0000000000000000",
      list: "GET /v1/platforms",
      says: "Platform removed.",
    },
    {
      page: "settingsApiKeys",
      button: "Revoke Backend",
      confirm: "Revoke",
      call: "DELETE /v1/api_keys/key_01jf8k2m4q0000000000000000",
      list: "GET /v1/api_keys",
      says: "API key revoked.",
    },
    {
      page: "settingsAgentTokens",
      button: "Revoke Claude Code",
      confirm: "Revoke",
      call: "DELETE /v1/agent_tokens/agt_01jf8k2m4q0000000000000000",
      list: "GET /v1/agent_tokens",
      says: "Agent token revoked.",
    },
    {
      page: "realtime",
      button: "Delete chat",
      confirm: "Delete",
      call: "DELETE /v1/realtime/room_rules/chat",
      list: "GET /v1/realtime/room_rules",
      says: "The chat rule is deleted.",
    },
    {
      page: "emailTopics",
      button: "Delete news",
      confirm: "Delete topic",
      typed: "news",
      call: "DELETE /v1/email/topics/news",
      list: "GET /v1/email/topics",
      says: "The news topic is deleted.",
    },
    {
      page: "webhooks",
      button: `Delete ${orders.url}`,
      confirm: "Delete",
      call: `DELETE /v1/webhooks/${orders.id}`,
      list: "GET /v1/webhooks",
      says: "Webhook deleted.",
    },
  ];

  for (const row of rows) {
    test(`${row.page}: ${row.button}`, async ({ page, api }) => {
      await visit(page, api, row.page);
      api.set(row.call, deleted);
      const button = page.getByRole("button", {
        name: row.button,
        exact: true,
      });
      await press(button);
      const dialog = page.getByRole("dialog");
      if (row.typed) {
        await dialog.getByRole("textbox").fill(row.typed);
      }
      api.set(
        row.list,
        row.page === "members"
          ? { status: 200, body: listPage([adminMember]) }
          : none,
      );
      await press(dialog.getByRole("button", { name: row.confirm }).last());
      await expect(said(page)).toHaveText(row.says);
      await expect(button).toHaveCount(0);
      await keepsFocus(page);
    });
  }

  test("an invitation: a new link and Revoke", async ({ page, api }) => {
    const invitation = {
      id: "inv_01jf8k2m4q0000000000000001",
      email: "lin@example.com",
      role: "developer",
      invited_by: null,
      created_at: "2026-12-10T12:00:00Z",
      expires_at: "2027-12-17T12:00:00Z",
    };
    openAs(api, "members", "admin");
    api.set("GET /v1/invitations", {
      status: 200,
      body: listPage([invitation]),
    });
    api.set(`DELETE /v1/invitations/${invitation.id}`, deleted);
    await page.goto(visits.members.url);
    await hydrated(page);
    const button = page.getByRole("button", {
      name: /^Revoke.*lin@example\.com/,
    });
    await press(button);
    const dialog = page.getByRole("dialog");
    api.set("GET /v1/invitations", none);
    await press(dialog.getByRole("button", { name: "Revoke" }));
    await expect(said(page)).toHaveText("Invitation revoked.");
    await keepsFocus(page);
  });
});

test.describe("a control that leaves the page hands its focus on", () => {
  test("Make active", async ({ page, api }) => {
    openAs(api, "functions", "admin");
    const older = "dpl_01jf8k2m4q0000000000000002";
    api.set("GET /v1/functions/hello/deployments", {
      status: 200,
      body: listPage([deployment(), deployment({ id: older, active: false })]),
    });
    api.set(`POST /v1/functions/hello/deployments/${older}/activate`, {
      status: 200,
      body: deployment({ id: older }),
    });
    await page.goto(visits.functions.url + "&function=hello");
    await hydrated(page);
    const button = page.getByRole("button", {
      name: `Make deployment ${older} active`,
    });
    await expect(button).toBeVisible();
    api.set("GET /v1/functions/hello/deployments", {
      status: 200,
      body: listPage([
        deployment({ active: false }),
        deployment({ id: older, active: true }),
      ]),
    });
    await press(button);
    await expect(button).toHaveCount(0);
    await keepsFocus(page);
  });

  test("Cancel build", async ({ page, api }) => {
    openAs(api, "functions", "admin");
    api.set("GET /v1/functions/hello/builds", {
      status: 200,
      body: listPage([build({ status: "building", finished_at: null })]),
    });
    api.set(`POST /v1/functions/hello/builds/${buildId}/cancel`, {
      status: 200,
      body: build({ status: "canceled" }),
    });
    await page.goto(visits.functions.url + "&function=hello");
    await hydrated(page);
    const button = page.getByRole("button", {
      name: `Cancel build ${buildId}`,
    });
    await expect(button).toBeVisible();
    api.set("GET /v1/functions/hello/builds", {
      status: 200,
      body: listPage([build({ status: "canceled", deployment_id: null })]),
    });
    await press(button);
    await expect(button).toHaveCount(0);
    await keepsFocus(page);
  });

  for (const key of ["functionGitHub", "siteGitHub"] as const) {
    test(`Change and Cancel on ${key}`, async ({ page, api }) => {
      await visit(page, api, key);
      await press(page.getByRole("button", { name: "Change", exact: true }));
      const cancel = page.getByRole("button", { name: "Cancel", exact: true });
      await expect(cancel).toBeVisible();
      await keepsFocus(page);
      await press(cancel);
      await expect(cancel).toHaveCount(0);
      await keepsFocus(page);
    });
  }

  test("the banner of a webhook that turned itself off", async ({
    page,
    api,
  }) => {
    openAs(api, "webhooks", "admin");
    const off = {
      ...orders,
      enabled: false,
      disabled_reason: "failing",
      failing_since: "2026-12-05T10:00:00Z",
    };
    api.set("GET /v1/webhooks", { status: 200, body: listPage([off]) });
    api.set(`PATCH /v1/webhooks/${orders.id}`, { status: 200, body: orders });
    await page.goto(visits.webhooks.url);
    await hydrated(page);
    const button = page.getByRole("button", { name: `Turn on ${orders.url}` });
    await expect(button).toBeVisible();
    api.set("GET /v1/webhooks", { status: 200, body: listPage([orders]) });
    await press(button);
    await expect(said(page)).toHaveText("The webhook is on.");
    await expect(button).toHaveCount(0);
    await keepsFocus(page);
  });

  test("Clear filters on the audit log", async ({ page, api }) => {
    openAs(api, "auditLog", "admin");
    await page.goto(`${visits.auditLog.url}?action=project.created`);
    await hydrated(page);
    const button = page.getByRole("button", { name: /^Clear/ }).first();
    await press(button);
    await expect(button).toHaveCount(0);
    await keepsFocus(page);
  });
});

test.describe("Load more", () => {
  const project = (n: number) => ({
    ...sampleProject,
    id: `prj_01jf8k2m4q000000000000000${n}`,
    name: `app-${n}`,
  });

  test("keeps focus while it loads, then on the note that ends the list", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/projects",
      { status: 200, body: listPage([project(1)], "next") },
      { status: 200, body: listPage([project(2)]) },
    );
    await page.goto("./");
    await hydrated(page);
    const more = page
      .getByRole("main")
      .getByRole("button", { name: "Load more" });
    await press(more);
    await expect(page.getByText("app-2")).toBeVisible();
    await expect(more).toHaveCount(0);
    await expect(
      page.getByRole("main").getByText("Nothing more to load."),
    ).toBeFocused();
  });

  test("a page that fails keeps the rows, says why and tries again", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/projects",
      { status: 200, body: listPage([project(1)], "next") },
      problem(503, "internal.unavailable", "The database is starting.", {
        hint: "Try again in a minute.",
      }),
      { status: 200, body: listPage([project(2)]) },
    );
    await page.goto("./");
    await hydrated(page);
    const main = page.getByRole("main");
    await press(main.getByRole("button", { name: "Load more" }));
    const alert = main.getByRole("alert").filter({ hasText: "starting" });
    await expect(alert).toContainText("Try again in a minute.");
    await expect(main.getByText("app-1")).toBeVisible();
    await main.getByRole("button", { name: "Try again" }).click();
    await expect(main.getByText("app-2")).toBeVisible();
    await expect(alert).toHaveCount(0);
  });
});

test("a webhook can go while the event types fail, and Add says they did", async ({
  page,
  api,
}) => {
  openAs(api, "webhooks", "admin");
  api.set(
    "GET /v1/webhooks/event_types",
    problem(503, "internal.unavailable", "The event types did not load."),
  );
  await page.goto(visits.webhooks.url);
  await hydrated(page);
  await press(page.getByRole("button", { name: "Add webhook" }));
  const add = page.getByRole("dialog", { name: "Add webhook" });
  await expect(
    add.getByRole("alert").filter({ hasText: "did not load" }),
  ).toBeVisible();
  await escape(page, add);
  await press(
    page.getByRole("button", { name: `Rotate the secret of ${orders.url}` }),
  );
  const rotate = page.getByRole("dialog", {
    name: "Rotate the signing secret?",
  });
  await expect(rotate.getByRole("button", { name: /^Rotate/ })).toBeEnabled();
  await escape(page, rotate);
  api.set(`DELETE /v1/webhooks/${orders.id}`, deleted);
  await press(page.getByRole("button", { name: `Delete ${orders.url}` }));
  await press(
    page.getByRole("dialog").getByRole("button", { name: "Delete" }).last(),
  );
  await expect(said(page)).toHaveText("Webhook deleted.");
});

test("an event taken out while the types were not read stays out", async ({
  page,
  api,
}) => {
  openAs(api, "webhooks", "admin");
  const stored = { ...orders, events: ["user.created", "user.deleted"] };
  api.set("GET /v1/webhooks", {
    status: 200,
    body: { data: [stored], next_cursor: null },
  });
  api.set(
    "GET /v1/webhooks/event_types",
    problem(503, "internal.unavailable", "The event types did not load."),
  );
  api.set(`PATCH /v1/webhooks/${stored.id}`, { status: 200, body: stored });
  await page.goto(visits.webhooks.url);
  await hydrated(page);
  await press(page.getByRole("button", { name: `Edit ${stored.url}` }));
  const edit = page.getByRole("dialog");
  await edit.getByLabel("More patterns (optional)").fill("user.created");
  api.set("GET /v1/webhooks/event_types", {
    status: 200,
    body: {
      data: ["user.created", "user.deleted"].map((type) => ({
        type,
        area: "auth",
        description: type,
        resource: null,
        topic: null,
      })),
    },
  });
  await edit.getByRole("button", { name: "Try again" }).click();
  await expect(
    edit.getByRole("checkbox", { name: "user.created" }),
  ).toBeChecked();
  await expect(
    edit.getByRole("checkbox", { name: "user.deleted" }),
  ).not.toBeChecked();
  await edit.getByRole("button", { name: "Save" }).click();
  await expect(edit).toBeHidden();
  expect(api.sent(`PATCH /v1/webhooks/${stored.id}`)[0]!.body).toEqual({
    events: ["user.created"],
  });
});

test("a refresh that fails over an empty list says so", async ({
  page,
  api,
}) => {
  openAs(api, "webhooks", "admin");
  api.set("GET /v1/webhooks", {
    status: 200,
    body: { data: [], next_cursor: null },
  });
  await page.goto(visits.webhooks.url);
  await hydrated(page);
  await expect(page.getByText("No webhooks yet")).toBeVisible();
  api.set(
    "GET /v1/webhooks",
    problem(503, "internal.unavailable", "The webhooks did not load."),
  );
  await page.evaluate(() =>
    window.dispatchEvent(new Event("visibilitychange")),
  );
  await expect(
    page.getByRole("alert").filter({ hasText: "did not load" }),
  ).toBeVisible();
  await expect(page.getByText("No webhooks yet")).toHaveCount(0);
});
