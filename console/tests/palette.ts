import type { Page } from "@playwright/test";

import type {
  EmailTemplate,
  EmailTemplateSummary,
  Webhook,
  WebhookMessage,
} from "@orvano/management";

import type { PaletteActionId } from "../src/palette/actions";
import { answerPlan } from "./database";
import {
  expect,
  page as apiPage,
  sampleProject,
  sampleSchema,
  type ApiMock,
} from "./fixtures";
import { answerFunction, fnInfo } from "./functions";
import { answerSite } from "./sites";
import { answerBucket, bucket } from "./storage";
import { hydrated } from "./helpers";

/** Whether the page runs on macOS, by the console's own rule (`isMac()` in `src/lib/keys.ts`). */
export async function onMac(page: Page): Promise<boolean> {
  return page.evaluate(() => {
    const nav = navigator as Navigator & {
      userAgentData?: { platform?: string };
    };
    return /mac|iphone|ipad/i.test(nav.userAgentData?.platform ?? nav.platform);
  });
}

/** The palette shortcut on this platform: ⌘K on macOS, Ctrl+K elsewhere (spec 0088, AC-1). */
export async function paletteKey(page: Page): Promise<string> {
  return (await onMac(page)) ? "Meta+k" : "Control+k";
}

/** The shortcut that must not open the palette on this platform (Ctrl+K on macOS, ⌘K elsewhere). */
export async function otherKey(page: Page): Promise<string> {
  return (await onMac(page)) ? "Control+k" : "Meta+k";
}

export const palette = (page: Page) =>
  page.getByRole("dialog", { name: "Command palette" });

export const paletteInput = (page: Page) => palette(page).getByRole("combobox");

/** Opens `path`, waits for React, and opens the palette with the keyboard. */
export async function openPalette(page: Page, path?: string) {
  if (path) {
    await page.goto(path);
    await hydrated(page);
  }
  await page.keyboard.press(await paletteKey(page));
  await expect(palette(page)).toBeVisible();
  await expect(paletteInput(page)).toBeFocused();
}

/** Types `text` in the palette and waits for `option` to be the highlighted item, then chooses it with Enter. */
export async function choose(
  page: Page,
  text: string,
  option: string | RegExp,
) {
  await paletteInput(page).fill(text);
  const item = palette(page).getByRole("option", { name: option }).first();
  await item.click();
}

// The resources every catalog action needs, answered by the mock (spec 0088, AC-19).

export const shipped: EmailTemplate = {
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

const shippedSummary: EmailTemplateSummary = {
  id: shipped.id,
  key: shipped.key,
  name: shipped.name,
  description: shipped.description,
  subject: shipped.subject,
  variables: shipped.variables,
  topic_only: shipped.topic_only,
  created_at: shipped.created_at,
  updated_at: shipped.updated_at,
};

export const orders: Webhook = {
  id: "whk_01jf8k2m4q0000000000000001",
  url: "https://api.example.com/orvano",
  events: ["db.row.created"],
  description: "Orders",
  enabled: true,
  disabled_reason: null,
  failing_since: null,
  secret_rotated_at: null,
  previous_secret_expires_at: null,
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
  last_delivery: null,
};

export const testMessage: WebhookMessage = {
  id: "msg_01jf8k2m4q0000000000000012",
  webhook_id: orders.id,
  event_id: "evt_01jf8k2m4q0000000000000012",
  event_type: "webhook.test",
  test: true,
  status: "pending",
  attempt_count: 0,
  next_attempt_at: null,
  response_status: null,
  error: null,
  duration_ms: null,
  created_at: "2026-12-10T12:01:00.000000Z",
  completed_at: null,
};

/** One table (`posts`, with `authors`), bucket (`photos`), function (`hello`), template and webhook. */
export function answerResources(api: ApiMock) {
  api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
  answerBucket(api, bucket("photos"));
  answerFunction(api, fnInfo());
  api.set("GET /v1/email/templates", {
    status: 200,
    body: apiPage([shippedSummary]),
  });
  api.set(`GET /v1/email/templates/${shipped.key}`, {
    status: 200,
    body: shipped,
  });
  api.set("GET /v1/webhooks", { status: 200, body: apiPage([orders]) });
  api.set(`GET /v1/webhooks/${orders.id}`, { status: 200, body: orders });
  api.set(`GET /v1/webhooks/${orders.id}/messages`, {
    status: 200,
    body: apiPage([]),
  });
  api.set(`POST /v1/webhooks/${orders.id}/send_test`, {
    status: 200,
    body: testMessage,
  });
  api.set(`GET /v1/webhooks/${orders.id}/messages/${testMessage.id}`, {
    status: 200,
    body: { ...testMessage, body: "{}", attempts: [] },
  });
  answerSite(api);
  answerPlan(api);
}

/** The resource a target action is run on, by its palette item value. */
export const targetItem: Partial<Record<PaletteActionId, string>> = {
  "database.add_column": "table:posts",
  "database.add_index": "table:posts",
  "database.insert_row": "table:posts",
  "database.rename_table": "table:posts",
  "database.drop_table": "table:posts",
  "storage.upload": "bucket:photos",
  "storage.delete_bucket": "bucket:photos",
  "functions.deploy": "function:hello",
  "functions.add_trigger": "function:hello",
  "functions.delete": "function:hello",
  "sites.deploy": "site:web",
  "email.delete_template": `email_template:${shipped.key}`,
  "webhooks.send_test": `webhook:${orders.id}`,
  "webhooks.rotate_secret": `webhook:${orders.id}`,
  "webhooks.delete": `webhook:${orders.id}`,
};

/** What each action does when it runs, checked by the catalog loop (AC-19): a dialog by name, or something else. */
export type Effect =
  | { dialog: string | RegExp }
  | { focused: string }
  | { request: string }
  | { upload: true }
  | { theme: "light" | "dark" | "system" }
  | { sidebar: true }
  | { opens: string }
  | { announced: RegExp };

export const effects: Record<PaletteActionId, Effect> = {
  "theme.system": { theme: "system" },
  "theme.light": { theme: "light" },
  "theme.dark": { theme: "dark" },
  "sidebar.toggle": { sidebar: true },
  "account.change_password": { dialog: "Change password" },
  "account.sign_out": { request: "DELETE /v1/account/session" },
  "account.sign_out_everywhere": { dialog: "Sign out everywhere?" },
  "feedback.report": {
    opens: "https://github.com/orvanohq/orvano/issues/new/choose",
  },
  "project.copy_id": {
    announced: new RegExp(
      `Project ID copied|The project ID is ${sampleProject.id}`,
    ),
  },
  "project.new": { dialog: "New project" },
  "members.invite": { dialog: "Invite member" },
  "backups.open": { focused: "Backups" },
  "updates.open": { focused: "Updates" },
  "backups.back_up_now": { request: "POST /v1/backups" },
  "database.create": { dialog: "Create database" },
  "database.new_table": { dialog: "New table" },
  "database.add_column": { dialog: "Add column to posts" },
  "database.add_index": { dialog: "Add index on posts" },
  "database.insert_row": { dialog: "Insert row" },
  "database.rename_table": { dialog: "Rename posts" },
  "database.drop_table": { dialog: "Review migration" },
  "database.backups": { request: "GET /v1/db/backups" },
  "storage.new_bucket": { dialog: "New bucket" },
  "storage.upload": { upload: true },
  "storage.delete_bucket": { dialog: "Delete photos?" },
  "functions.new": { dialog: "New function" },
  "functions.deploy": { dialog: "Deploy hello" },
  "functions.add_trigger": { dialog: "Add trigger" },
  "functions.add_secret": { dialog: "Add secret" },
  "functions.delete": { dialog: "Delete hello?" },
  "sites.new": { dialog: "New site" },
  "sites.deploy": { dialog: "Deploy web" },
  "sites.add_domain": { dialog: "Add domain" },
  "email.new_template": { dialog: "New template" },
  "email.new_topic": { dialog: "New topic" },
  "email.delete_template": { dialog: `Delete the ${shipped.key} template?` },
  "webhooks.add": { dialog: "Add webhook" },
  "webhooks.send_test": {
    request: `POST /v1/webhooks/${orders.id}/send_test`,
  },
  "webhooks.rotate_secret": { dialog: "Rotate the signing secret?" },
  "webhooks.delete": { dialog: "Delete this webhook?" },
  "realtime.add_rule": { dialog: "Add room rule" },
  "ai.issue_token": { dialog: "Issue agent token" },
  "settings.add_platform": { dialog: "Add platform" },
  "settings.create_api_key": { dialog: "Create API key" },
  "settings.rotate_signing_key": { dialog: "Rotate signing key?" },
  "settings.rename_project": { focused: "Name" },
  "settings.export_config": { request: "GET /v1/webhooks" },
  "settings.delete_project": { dialog: `Delete ${sampleProject.name}?` },
};

/** A palette item by its cmdk value. */
export const item = (page: Page, value: string) =>
  palette(page).locator(`[cmdk-item][data-value="${value}"]`);

/** Chooses action `id` in an open palette, and its target when it has one. */
export async function runAction(page: Page, id: PaletteActionId, text: string) {
  await paletteInput(page).fill(text);
  await item(page, id).click();
  const target = targetItem[id];
  if (target) {
    await item(page, target).click();
  }
}

/** Checks that `effect` happened (AC-19's catalog loop). */
export async function expectEffect(
  page: Page,
  api: ApiMock,
  effect: Effect,
  seen: { chooser: boolean; opened: string[] },
) {
  if ("dialog" in effect) {
    await expect(
      page.getByRole("dialog", { name: effect.dialog }),
    ).toBeVisible();
  } else if ("focused" in effect) {
    await expect(
      page.getByLabel(effect.focused, { exact: true }),
    ).toBeFocused();
  } else if ("request" in effect) {
    await expect.poll(() => api.sent(effect.request).length).toBeGreaterThan(0);
  } else if ("upload" in effect) {
    // The picker opens, or, without a fresh user activation, the Upload button takes focus with a hint.
    await expect
      .poll(
        async () =>
          seen.chooser ||
          (await page
            .getByRole("button", { name: "Upload", exact: true })
            .evaluate((button) => button === document.activeElement)),
      )
      .toBe(true);
  } else if ("opens" in effect) {
    await expect.poll(() => seen.opened).toEqual([effect.opens]);
  } else if ("theme" in effect) {
    await expect
      .poll(() => page.evaluate(() => localStorage.getItem("orvano-theme")))
      .toBe(effect.theme);
  } else if ("sidebar" in effect) {
    await expect(page.getByRole("button", { name: "Sidebar" })).toHaveAttribute(
      "aria-expanded",
      "false",
    );
  } else {
    await expect(page.locator("#palette-announcer")).toHaveText(
      effect.announced,
    );
  }
}
