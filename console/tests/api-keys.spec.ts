import { readFileSync } from "node:fs";
import { join } from "node:path";

import AxeBuilder from "@axe-core/playwright";
import type { Locator, Page } from "@playwright/test";
import type { ApiKey, NewApiKey } from "@orvano/management";

import {
  apiScopes,
  forwardScope,
  workScopes,
} from "../src/project-settings/api-keys";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const settings = projectPath("/project/settings/api-keys/");
const secret = "ork_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";

const live: ApiKey = {
  id: "key_01jf8k2m4q0000000000000000",
  project_id: sampleProject.id,
  name: "Backend",
  scopes: ["auth.read", "database.read", "storage.write"],
  secret_hint: "cdef",
  status: "live",
  expires_at: "2027-03-01T10:00:00.000000Z",
  revoked_at: null,
  last_used_at: null,
  rolled_to_id: null,
  created_at: "2026-12-01T10:00:00.000000Z",
  updated_at: "2026-12-01T10:00:00.000000Z",
};

const revoked: ApiKey = {
  ...live,
  id: "key_01jf8k2m4q0000000000000001",
  name: "Old worker",
  status: "revoked",
  revoked_at: "2026-12-01T11:00:00.000000Z",
};

const created: NewApiKey = { ...live, secret };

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
  return page.getByRole("region", { name: "API keys" });
}

test.describe("project settings, api keys", () => {
  test("its page sits between Platforms and Agent tokens in the Settings panel", async ({
    page,
  }) => {
    await page.goto(settings);
    await expect(section(page)).toBeVisible();
    const items = await page
      .getByRole("navigation", { name: "Settings" })
      .getByRole("link")
      .allTextContents();
    const at = items.indexOf("API keys");
    expect(items[at - 1]).toBe("Platforms");
    expect(items[at + 1]).toBe("Agent tokens");
  });

  test("lists keys with the project header, the masked key, two scopes and the rest", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/api_keys", { status: 200, body: listPage([live]) });
    await page.goto(settings);
    const keys = section(page);
    const row = keys.getByRole("row", { name: /Backend/ });
    await expect(row.getByText("ork_…cdef")).toBeVisible();
    await expect(row.getByText("auth.read", { exact: true })).toBeVisible();
    await expect(row.getByText("storage.write", { exact: true })).toHaveCount(
      0,
    );
    await row.getByText("+1").click();
    await expect(
      row.getByText("auth.read, database.read, storage.write"),
    ).toBeVisible();
    await expect(row.getByText("Never")).toBeVisible();
    await expect(
      keys.getByText("Last used is updated at most every 5 minutes."),
    ).toBeVisible();
    expect(api.sent("GET /v1/api_keys")[0].headers["orvano-project"]).toBe(
      sampleProject.id,
    );
  });

  test("the empty state warns against client side keys", async ({ page }) => {
    await page.goto(settings);
    await expect(
      section(page).getByText(
        "No API keys yet. Create one for your backend. Never put a server key in an app or a web page.",
      ),
    ).toBeVisible();
  });

  test("the switch asks for revoked and expired keys too, and they have no actions", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/api_keys",
      { status: 200, body: listPage([live]) },
      { status: 200, body: listPage([live, revoked]) },
    );
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByLabel("Show revoked and expired").click();
    const row = section(page).getByRole("row", { name: /Old worker/ });
    await expect(row.getByText("Revoked")).toBeVisible();
    await expect(row.getByRole("button")).toHaveCount(0);
    await expect
      .poll(() => api.requests.filter((r) => r.path === "/v1/api_keys").length)
      .toBeGreaterThan(1);
  });

  test("a load failure offers to try again", async ({ page, api }) => {
    api.set("GET /v1/api_keys", problem(503, "service.unavailable", "Down."));
    await page.goto(settings);
    await expect(
      section(page).getByRole("button", { name: "Try again" }),
    ).toBeVisible();
  });

  for (const [choice, check] of [
    [
      "90 days",
      (sent: string | null) =>
        Math.round((Date.parse(sent!) - Date.now()) / 86400000) === 90,
    ],
    [
      "30 days",
      (sent: string | null) =>
        Math.round((Date.parse(sent!) - Date.now()) / 86400000) === 30,
    ],
    [
      "1 year",
      (sent: string | null) =>
        Math.round((Date.parse(sent!) - Date.now()) / 86400000) === 365,
    ],
    ["No expiry", (sent: string | null) => sent === null],
  ] as const) {
    test(`creates a key with Select all and ${choice}, and shows the secret once`, async ({
      page,
      api,
    }) => {
      api.set("POST /v1/api_keys", { status: 201, body: created });
      await page.goto(settings);
      await hydrated(page);
      await section(page)
        .getByRole("button", { name: "Create API key" })
        .click();
      const dialog = page.getByRole("dialog", { name: "Create API key" });
      await expect(
        dialog.getByRole("radio", { name: "90 days" }),
      ).toBeChecked();
      await dialog.getByLabel("Name").fill("Backend");
      await dialog.getByRole("button", { name: "Select all" }).click();
      await dialog.getByRole("radio", { name: choice }).check();
      await dialog.getByRole("button", { name: "Create key" }).click();

      const shown = page.getByRole("dialog", { name: "Your new API key" });
      await expect(shown.getByLabel("Secret key")).toHaveValue(secret);
      await expect(
        shown.getByText(
          "This is the only time this key is shown. Store it somewhere safe.",
        ),
      ).toBeVisible();

      const body = api.sent("POST /v1/api_keys")[0].body as {
        name: string;
        scopes: string[];
        expires_at: string | null;
      };
      expect(body.name).toBe("Backend");
      expect(body.scopes).toEqual([...workScopes]);
      expect(check(body.expires_at)).toBe(true);
    });
  }

  test("a custom date sends the end of that local day", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/api_keys", { status: 201, body: created });
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Create API key" }).click();
    const dialog = page.getByRole("dialog", { name: "Create API key" });
    await dialog.getByLabel("Name").fill("Backend");
    await dialog.getByRole("checkbox", { name: /database\.read/ }).click();
    await dialog.getByRole("radio", { name: "A custom date" }).check();
    await dialog.getByLabel("Expiry date").fill("2030-06-15");
    await dialog.getByRole("button", { name: "Create key" }).click();
    await expect(
      page.getByRole("dialog", { name: "Your new API key" }),
    ).toBeVisible();

    const body = api.sent("POST /v1/api_keys")[0].body as {
      expires_at: string;
      scopes: string[];
    };
    expect(body.scopes).toEqual(["database.read"]);
    const local = await page.evaluate(() =>
      new Date(2030, 5, 15, 23, 59, 59, 999).toISOString(),
    );
    expect(body.expires_at).toBe(local);
  });

  test("the forwarding scope stands alone: choosing it clears the others, and the reverse (spec 0026, AC-15)", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/api_keys", { status: 201, body: created });
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Create API key" }).click();
    const dialog = page.getByRole("dialog", { name: "Create API key" });
    await dialog.getByLabel("Name").fill("Next.js");
    const forward = dialog.getByRole("checkbox", {
      name: `Forward client addresses (${forwardScope})`,
    });
    const read = dialog.getByRole("checkbox", { name: /auth\.read/ });

    await dialog.getByRole("button", { name: "Select all" }).click();
    await expect(forward).not.toBeChecked();
    await forward.click();
    await expect(forward).toBeChecked();
    await expect(read).not.toBeChecked();
    await read.click();
    await expect(forward).not.toBeChecked();
    await read.click();
    await forward.click();

    await dialog.getByRole("button", { name: "Create key" }).click();
    await expect(
      page.getByRole("dialog", { name: "Your new API key" }),
    ).toBeVisible();
    const body = api.sent("POST /v1/api_keys")[0].body as { scopes: string[] };
    expect(body.scopes).toEqual([forwardScope]);
  });

  test("no scope chosen is refused before any call, and the limit shows in the dialog", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/api_keys",
      problem(
        409,
        "api_key.limit_reached",
        "The project already holds 100 live API keys, the most this instance allows.",
      ),
    );
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Create API key" }).click();
    const dialog = page.getByRole("dialog", { name: "Create API key" });
    await dialog.getByLabel("Name").fill("Backend");
    await dialog.getByRole("button", { name: "Create key" }).click();
    await expect(dialog.getByText("Choose at least one scope.")).toBeVisible();
    expect(api.sent("POST /v1/api_keys")).toHaveLength(0);

    await dialog.getByRole("checkbox", { name: /auth\.read/ }).click();
    await dialog.getByRole("button", { name: "Create key" }).click();
    await expect(
      dialog.getByRole("alert").filter({ hasText: "100 live API keys" }),
    ).toBeVisible();
  });

  test("the secret view closes only with Done and the secret is gone after", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/api_keys", { status: 201, body: created });
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Create API key" }).click();
    const dialog = page.getByRole("dialog", { name: "Create API key" });
    await dialog.getByLabel("Name").fill("Backend");
    await dialog.getByRole("checkbox", { name: /auth\.read/ }).click();
    await dialog.getByRole("button", { name: "Create key" }).click();

    const shown = page.getByRole("dialog", { name: "Your new API key" });
    await expect(shown).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(shown).toBeVisible();
    await page.mouse.click(5, 5);
    await expect(shown).toBeVisible();
    await expect(shown.getByRole("button", { name: "Close" })).toHaveCount(0);

    await shown.getByRole("button", { name: "Done" }).click();
    await expect(shown).toHaveCount(0);
    await expect(page.getByText(secret)).toHaveCount(0);
    expect(
      await page.evaluate(
        () =>
          JSON.stringify({ ...localStorage }) +
          JSON.stringify({ ...sessionStorage }),
      ),
    ).not.toContain(secret);

    await section(page).getByRole("button", { name: "Create API key" }).click();
    await expect(
      page.getByRole("dialog", { name: "Create API key" }).getByLabel("Name"),
    ).toHaveValue("");
  });

  for (const [label, seconds] of [
    ["Now", 0],
    ["1 hour", 3600],
    ["24 hours", 86400],
    ["7 days", 604800],
  ] as const) {
    test(`rolls a key with a grace period of ${label}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/api_keys", { status: 200, body: listPage([live]) });
      api.set(`POST /v1/api_keys/${live.id}/roll`, {
        status: 201,
        body: created,
      });
      await page.goto(settings);
      await hydrated(page);
      await section(page).getByRole("button", { name: "Roll Backend" }).click();
      const dialog = page.getByRole("dialog", { name: "Roll Backend?" });
      await expect(
        dialog.getByRole("radio", { name: "24 hours" }),
      ).toBeChecked();
      await dialog.getByRole("radio", { name: label }).check();
      await dialog.getByRole("button", { name: "Roll key" }).click();
      await expect(
        page
          .getByRole("dialog", { name: "Your new API key" })
          .getByLabel("Secret key"),
      ).toHaveValue(secret);
      expect(api.sent(`POST /v1/api_keys/${live.id}/roll`)[0].body).toEqual({
        grace_period_seconds: seconds,
      });
    });
  }

  test("a roll refused as already rolled shows in the dialog", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/api_keys", { status: 200, body: listPage([live]) });
    api.set(
      `POST /v1/api_keys/${live.id}/roll`,
      problem(409, "api_key.already_rolled", "The API key was already rolled."),
    );
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Roll Backend" }).click();
    const dialog = page.getByRole("dialog", { name: "Roll Backend?" });
    await dialog.getByRole("button", { name: "Roll key" }).click();
    await expect(
      dialog.getByRole("alert").filter({ hasText: "already rolled" }),
    ).toBeVisible();
  });

  test("a rolled key that still works says until when", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/api_keys", {
      status: 200,
      body: listPage([
        { ...live, rolled_to_id: "key_01jf8k2m4q0000000000000009" },
      ]),
    });
    await page.goto(settings);
    await expect(
      section(page).getByText(/Replaced, works until/),
    ).toBeVisible();
    await expect(
      section(page).getByRole("button", { name: "Roll Backend" }),
    ).toHaveCount(0);
  });

  test("renames a key", async ({ page, api }) => {
    api.set("GET /v1/api_keys", { status: 200, body: listPage([live]) });
    api.set(`PATCH /v1/api_keys/${live.id}`, {
      status: 200,
      body: { ...live, name: "Worker" },
    });
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Rename Backend" }).click();
    const dialog = page.getByRole("dialog", { name: "Rename key" });
    await dialog.getByLabel("Name").fill("Worker");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toHaveCount(0);
    expect(api.sent(`PATCH /v1/api_keys/${live.id}`)[0].body).toEqual({
      name: "Worker",
    });
  });

  test("revokes a key after a confirm that names it", async ({ page, api }) => {
    api.set(
      "GET /v1/api_keys",
      { status: 200, body: listPage([live]) },
      { status: 200, body: listPage([]) },
    );
    api.set(`DELETE /v1/api_keys/${live.id}`, { status: 204 });
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Revoke Backend" }).click();
    const dialog = page.getByRole("dialog", { name: "Revoke Backend?" });
    await expect(
      dialog.getByText("Every call made with this key fails at once.", {
        exact: false,
      }),
    ).toBeVisible();
    await dialog.getByRole("button", { name: "Revoke key" }).click();
    await expect(
      section(page).getByText("No API keys yet.", { exact: false }),
    ).toBeVisible();
    expect(api.sent(`DELETE /v1/api_keys/${live.id}`)).toHaveLength(1);
  });

  test("a viewer sees the keys and the switch but no controls", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/api_keys", { status: 200, body: listPage([live]) });
    await page.goto(settings);
    await expect(
      section(page).getByRole("row", { name: /Backend/ }),
    ).toBeVisible();
    await expect(
      section(page).getByLabel("Show revoked and expired"),
    ).toBeVisible();
    await expect(
      section(page).getByRole("button", {
        name: /Create API key|Rename|Roll|Revoke/,
      }),
    ).toHaveCount(0);
  });

  test("the scope list equals the contract's enum", () => {
    const contract = JSON.parse(
      readFileSync(
        join(import.meta.dirname, "..", "..", "contract", "openapi.json"),
        "utf8",
      ),
    ) as {
      components: {
        schemas: Record<
          string,
          { properties: Record<string, { items: { enum: string[] } }> }
        >;
      };
    };
    expect([...apiScopes]).toEqual(
      contract.components.schemas.CreateApiKeyRequest!.properties.scopes!.items
        .enum,
    );
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds nothing on the API keys section and its dialogs in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/api_keys", {
      status: 200,
      body: listPage([live, revoked]),
    });
    api.set("POST /v1/api_keys", { status: 201, body: created });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(settings);
    await hydrated(page);
    await axe(page);
    await section(page).getByRole("button", { name: "Create API key" }).click();
    const dialog = page.getByRole("dialog", { name: "Create API key" });
    await expect(dialog).toBeVisible();
    await axe(page);
    await dialog.getByLabel("Name").fill("Backend");
    await dialog.getByRole("checkbox", { name: /auth\.read/ }).click();
    await dialog.getByRole("button", { name: "Create key" }).click();
    await expect(
      page.getByRole("dialog", { name: "Your new API key" }),
    ).toBeVisible();
    await axe(page);
  });

  test(`axe finds nothing on the roll dialog in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/api_keys", { status: 200, body: listPage([live]) });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Roll Backend" }).click();
    await expect(page.getByRole("dialog")).toBeVisible();
    await axe(page);
  });
}

/** Presses Tab until `target` has focus, so the test proves it is reachable by keyboard. */
async function tabTo(page: Page, target: Locator, max = 60) {
  for (let i = 0; i < max; i++) {
    if (await target.evaluate((el) => el === document.activeElement)) return;
    await page.keyboard.press("Tab");
  }
  await expect(target).toBeFocused();
}

/**
 * Closes `dialog` with Escape. Radix ignores an Escape that lands in the first moments after a dialog opens, before
 * its dismiss layer registers (no person types that fast), so the press repeats until the dialog is gone.
 */
async function escapeClose(page: Page, dialog: Locator) {
  await expect(async () => {
    await page.keyboard.press("Escape");
    await expect(dialog).toHaveCount(0, { timeout: 500 });
  }).toPass({ timeout: 5000 });
}

/** Moves through a radio group with the arrow keys until `target` is checked. */
async function arrowTo(page: Page, target: Locator, max = 8) {
  for (let i = 0; i < max && !(await target.isChecked()); i++) {
    await page.keyboard.press("ArrowDown");
  }
  await expect(target).toBeChecked();
}

test.describe("project settings, api keys by keyboard", () => {
  // covers: AC-19 (every control works by keyboard)
  test("creates a key with no expiry and closes the secret view by keyboard alone", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/api_keys", { status: 201, body: created });
    await page.goto(settings);
    await hydrated(page);

    const trigger = section(page).getByRole("button", {
      name: "Create API key",
    });
    await tabTo(page, trigger);
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Create API key" });
    await expect(dialog).toBeVisible();

    await tabTo(page, dialog.getByLabel("Name"));
    await page.keyboard.type("Backend");
    await tabTo(page, dialog.getByRole("checkbox", { name: /auth\.read/ }));
    await page.keyboard.press("Space");
    await tabTo(page, dialog.getByRole("radio", { name: "90 days" }));
    await arrowTo(page, dialog.getByRole("radio", { name: "No expiry" }));
    await tabTo(page, dialog.getByRole("button", { name: "Create key" }));
    await page.keyboard.press("Enter");

    const shown = page.getByRole("dialog", { name: "Your new API key" });
    await expect(shown.getByLabel("Secret key")).toHaveValue(secret);
    await tabTo(page, shown.getByRole("button", { name: "Done" }));
    await page.keyboard.press("Enter");
    await expect(shown).toHaveCount(0);
    await expect(trigger).toBeFocused();

    expect(api.sent("POST /v1/api_keys")[0].body).toEqual({
      name: "Backend",
      scopes: ["auth.read"],
      expires_at: null,
    });
  });

  test("Escape closes the create dialog without a call", async ({
    page,
    api,
  }) => {
    await page.goto(settings);
    await hydrated(page);
    const trigger = section(page).getByRole("button", {
      name: "Create API key",
    });
    await tabTo(page, trigger);
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Create API key" });
    await expect(dialog).toBeVisible();
    await escapeClose(page, dialog);
    expect(api.sent("POST /v1/api_keys")).toHaveLength(0);
  });

  // covers: AC-19 (WCAG 2.4.3: closing a dialog gives focus back to the control that opened it)
  test("closing the create dialog gives focus back to Create API key", async ({
    page,
  }) => {
    await page.goto(settings);
    await hydrated(page);
    const trigger = section(page).getByRole("button", {
      name: "Create API key",
    });
    await tabTo(page, trigger);
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Create API key" });
    await expect(dialog).toBeVisible();
    await escapeClose(page, dialog);
    await expect(trigger).toBeFocused({ timeout: 2000 });
  });

  test("rolls a key with a one hour grace by keyboard alone", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/api_keys", { status: 200, body: listPage([live]) });
    api.set(`POST /v1/api_keys/${live.id}/roll`, {
      status: 201,
      body: created,
    });
    await page.goto(settings);
    await hydrated(page);

    await tabTo(
      page,
      section(page).getByRole("button", { name: "Roll Backend" }),
    );
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Roll Backend?" });
    await tabTo(page, dialog.getByRole("radio", { name: "24 hours" }));
    await arrowTo(page, dialog.getByRole("radio", { name: "1 hour" }));
    await tabTo(page, dialog.getByRole("button", { name: "Roll key" }));
    await page.keyboard.press("Enter");

    await expect(
      page
        .getByRole("dialog", { name: "Your new API key" })
        .getByLabel("Secret key"),
    ).toHaveValue(secret);
    expect(api.sent(`POST /v1/api_keys/${live.id}/roll`)[0].body).toEqual({
      grace_period_seconds: 3600,
    });
  });

  test("renames and revokes a key by keyboard alone", async ({ page, api }) => {
    api.set(
      "GET /v1/api_keys",
      { status: 200, body: listPage([live]) },
      { status: 200, body: listPage([{ ...live, name: "Worker" }]) },
      { status: 200, body: listPage([]) },
    );
    api.set(`PATCH /v1/api_keys/${live.id}`, {
      status: 200,
      body: { ...live, name: "Worker" },
    });
    api.set(`DELETE /v1/api_keys/${live.id}`, { status: 204 });
    await page.goto(settings);
    await hydrated(page);

    await tabTo(
      page,
      section(page).getByRole("button", { name: "Rename Backend" }),
    );
    await page.keyboard.press("Enter");
    const rename = page.getByRole("dialog", { name: "Rename key" });
    const name = rename.getByLabel("Name");
    await tabTo(page, name);
    await page.keyboard.press("ControlOrMeta+a");
    await page.keyboard.type("Worker");
    await page.keyboard.press("Enter");
    await expect(rename).toHaveCount(0);
    expect(api.sent(`PATCH /v1/api_keys/${live.id}`)[0].body).toEqual({
      name: "Worker",
    });

    await tabTo(
      page,
      section(page).getByRole("button", { name: "Revoke Worker" }),
    );
    await page.keyboard.press("Enter");
    const confirm = page.getByRole("dialog", { name: "Revoke Worker?" });
    await tabTo(page, confirm.getByRole("button", { name: "Revoke key" }));
    await page.keyboard.press("Enter");
    await expect(
      section(page).getByText("No API keys yet.", { exact: false }),
    ).toBeVisible();
    expect(api.sent(`DELETE /v1/api_keys/${live.id}`)).toHaveLength(1);
  });
});

test.describe("project settings, api keys focus after a row dialog", () => {
  // covers: AC-19 (WCAG 2.4.3: closing a dialog gives focus back to the control that opened it)
  test("rename gives focus back to its row button after Escape and after Save", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/api_keys",
      { status: 200, body: listPage([live]) },
      { status: 200, body: listPage([{ ...live, name: "Worker" }]) },
    );
    api.set(`PATCH /v1/api_keys/${live.id}`, {
      status: 200,
      body: { ...live, name: "Worker" },
    });
    await page.goto(settings);
    await hydrated(page);
    const rename = section(page).getByRole("button", {
      name: "Rename Backend",
    });
    const dialog = page.getByRole("dialog", { name: "Rename key" });

    await tabTo(page, rename);
    await page.keyboard.press("Enter");
    await expect(dialog).toBeVisible();
    await escapeClose(page, dialog);
    await expect(rename).toBeFocused();

    await page.keyboard.press("Enter");
    await tabTo(page, dialog.getByLabel("Name"));
    await page.keyboard.press("ControlOrMeta+a");
    await page.keyboard.type("Worker");
    await page.keyboard.press("Enter");
    await expect(dialog).toHaveCount(0);
    await expect(
      section(page).getByRole("button", { name: "Rename Worker" }),
    ).toBeFocused();
  });

  test("roll gives focus back to its row button after Escape, and to Create API key once Roll is gone", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/api_keys",
      { status: 200, body: listPage([live]) },
      {
        status: 200,
        body: listPage([
          { ...live, rolled_to_id: "key_01jf8k2m4q0000000000000009" },
        ]),
      },
    );
    api.set(`POST /v1/api_keys/${live.id}/roll`, {
      status: 201,
      body: created,
    });
    await page.goto(settings);
    await hydrated(page);
    const roll = section(page).getByRole("button", { name: "Roll Backend" });
    const dialog = page.getByRole("dialog", { name: "Roll Backend?" });

    await tabTo(page, roll);
    await page.keyboard.press("Enter");
    await expect(dialog).toBeVisible();
    await escapeClose(page, dialog);
    await expect(roll).toBeFocused();

    await page.keyboard.press("Enter");
    await tabTo(page, dialog.getByRole("button", { name: "Roll key" }));
    await page.keyboard.press("Enter");
    const shown = page.getByRole("dialog", { name: "Your new API key" });
    await tabTo(page, shown.getByRole("button", { name: "Done" }));
    await page.keyboard.press("Enter");
    await expect(shown).toHaveCount(0);
    await expect(roll).toHaveCount(0);
    await expect(
      section(page).getByRole("button", { name: "Create API key" }),
    ).toBeFocused();
  });

  test("revoke gives focus back to its row button after Cancel, and to Create API key once the row is gone", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/api_keys",
      { status: 200, body: listPage([live]) },
      { status: 200, body: listPage([]) },
    );
    api.set(`DELETE /v1/api_keys/${live.id}`, { status: 204 });
    await page.goto(settings);
    await hydrated(page);
    const revoke = section(page).getByRole("button", {
      name: "Revoke Backend",
    });
    const dialog = page.getByRole("dialog", { name: "Revoke Backend?" });

    await tabTo(page, revoke);
    await page.keyboard.press("Enter");
    await tabTo(page, dialog.getByRole("button", { name: "Cancel" }));
    await page.keyboard.press("Enter");
    await expect(dialog).toHaveCount(0);
    await expect(revoke).toBeFocused();

    await page.keyboard.press("Enter");
    await tabTo(page, dialog.getByRole("button", { name: "Revoke key" }));
    await page.keyboard.press("Enter");
    await expect(
      section(page).getByText("No API keys yet.", { exact: false }),
    ).toBeVisible();
    await expect(
      section(page).getByRole("button", { name: "Create API key" }),
    ).toBeFocused();
    expect(api.sent(`DELETE /v1/api_keys/${live.id}`)).toHaveLength(1);
  });
});

test.describe("project settings, api keys from the row", () => {
  // covers: AC-7, AC-19 ("Replaced, works until" shows the row's own expiry)
  test("a replaced key shows its own expiry date and keeps rename and revoke", async ({
    page,
    api,
  }) => {
    const graceEnd = "2026-12-03T12:00:00.000000Z";
    api.set("GET /v1/api_keys", {
      status: 200,
      body: listPage([
        {
          ...live,
          expires_at: graceEnd,
          rolled_to_id: "key_01jf8k2m4q0000000000000009",
        },
      ]),
    });
    await page.goto(settings);
    await hydrated(page);
    const expected = await page.evaluate(
      (iso) =>
        new Intl.DateTimeFormat("en-US", {
          year: "numeric",
          month: "short",
          day: "numeric",
        }).format(new Date(iso)),
      graceEnd,
    );
    const row = section(page).getByRole("row", { name: /Backend/ });
    await expect(
      row.getByText(`Replaced, works until ${expected}`),
    ).toBeVisible();
    await expect(
      row.getByRole("button", { name: "Rename Backend" }),
    ).toBeVisible();
    await expect(
      row.getByRole("button", { name: "Revoke Backend" }),
    ).toBeVisible();
  });

  test("an expired key reads Expired and offers no actions", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/api_keys", {
      status: 200,
      body: listPage([{ ...live, name: "Lapsed", status: "expired" }]),
    });
    await page.goto(settings);
    await hydrated(page);
    const row = section(page).getByRole("row", { name: /Lapsed/ });
    await expect(row.getByText("Expired", { exact: true })).toBeVisible();
    await expect(row.getByRole("button")).toHaveCount(0);
  });
});
