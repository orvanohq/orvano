import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { SigningKey } from "@orvano/management";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const settings = projectPath("/project/settings/signing-keys/");

const jwk = (kid: string) => ({
  kty: "EC",
  crv: "P-256",
  x: "f83OJ3D2xF1Bg8vub9tLe1gHMzV76e8Tus9uPHvRVEU",
  y: "x_FEzRu9m36HLN_tue659LNpXW6pCyStikYjKIWI5a0",
  kid,
  alg: "ES256",
  use: "sig",
});

const current: SigningKey = {
  id: "sgk_01jf8k2m4q0000000000000002",
  algorithm: "ES256",
  status: "current",
  public_jwk: jwk("sgk_01jf8k2m4q0000000000000002"),
  created_at: "2026-12-05T10:00:00.000000Z",
  retires_at: null,
};

const retiring: SigningKey = {
  id: "sgk_01jf8k2m4q0000000000000001",
  algorithm: "ES256",
  status: "retiring",
  public_jwk: jwk("sgk_01jf8k2m4q0000000000000001"),
  created_at: "2026-12-01T10:00:00.000000Z",
  retires_at: "2026-12-05T10:20:00.000000Z",
};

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
  return page.getByRole("region", { name: "Signing keys" });
}

test.describe("project settings, signing keys", () => {
  test("its page sits between Agent tokens and Members in the Settings panel", async ({
    page,
  }) => {
    await page.goto(settings);
    await expect(section(page)).toBeVisible();
    const items = await page
      .getByRole("navigation", { name: "Settings" })
      .getByRole("link")
      .allTextContents();
    const at = items.indexOf("Signing keys");
    expect(items[at - 1]).toBe("Agent tokens");
    expect(items[at + 1]).toBe("Members");
  });

  test("lists current and retiring keys with the project header", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/signing_keys", {
      status: 200,
      body: listPage([current, retiring]),
    });
    await page.goto(settings);
    const rows = section(page).getByRole("row");
    await expect(rows.nth(1)).toContainText(current.id);
    await expect(rows.nth(1)).toContainText("Current");
    await expect(rows.nth(2)).toContainText(retiring.id);
    await expect(rows.nth(2)).toContainText("Retiring until");
    const sent = api.sent("GET /v1/signing_keys");
    expect(sent[0]!.headers["orvano-project"]).toBe(sampleProject.id);
  });

  test("an empty list says the first key is being made", async ({ page }) => {
    await page.goto(settings);
    await expect(
      section(page).getByText("first key is being made", { exact: false }),
    ).toBeVisible();
  });

  test("a load failure offers to try again", async ({ page, api }) => {
    api.set(
      "GET /v1/signing_keys",
      problem(503, "service.unavailable", "Down."),
      { status: 200, body: listPage([current]) },
    );
    await page.goto(settings);
    await section(page).getByRole("button", { name: "Try again" }).click();
    await expect(section(page).getByText(current.id)).toBeVisible();
  });

  test("rotates the key without revoking by keyboard alone", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/signing_keys",
      { status: 200, body: listPage([current]) },
      { status: 200, body: listPage([current, retiring]) },
    );
    api.set("POST /v1/signing_keys", { status: 201, body: current });
    await page.goto(settings);
    await hydrated(page);
    const rotate = section(page).getByRole("button", { name: "Rotate key" });
    await rotate.focus();
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Rotate signing key?" });
    await expect(dialog).toBeVisible();
    await expect(dialog.getByText("Every signed in user")).toHaveCount(0);
    await dialog.getByRole("button", { name: "Rotate key" }).focus();
    await page.keyboard.press("Enter");
    await expect(dialog).toBeHidden();
    await expect(rotate).toBeFocused();
    expect(api.sent("POST /v1/signing_keys")[0]!.body).toEqual({
      revoke_previous: false,
    });
    await expect(section(page).getByText(retiring.id)).toBeVisible();
  });

  test("revoke previous warns first and sends revoke_previous", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/signing_keys", {
      status: 200,
      body: listPage([current]),
    });
    api.set("POST /v1/signing_keys", { status: 201, body: current });
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Rotate key" }).click();
    const dialog = page.getByRole("dialog", { name: "Rotate signing key?" });
    await dialog.getByLabel("Revoke the previous key now").check();
    await expect(
      dialog.getByText(
        "Every signed in user's access token stops working until their app refreshes it.",
      ),
    ).toBeVisible();
    await dialog.getByRole("button", { name: "Rotate and revoke" }).click();
    await expect(dialog).toBeHidden();
    expect(api.sent("POST /v1/signing_keys")[0]!.body).toEqual({
      revoke_previous: true,
    });
  });

  test("the key limit shows in the dialog", async ({ page, api }) => {
    api.set("GET /v1/signing_keys", {
      status: 200,
      body: listPage([current]),
    });
    api.set(
      "POST /v1/signing_keys",
      problem(
        409,
        "signing_key.limit_reached",
        "The project already holds 5 signing keys that are current or retiring.",
      ),
    );
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByRole("button", { name: "Rotate key" }).click();
    const dialog = page.getByRole("dialog", { name: "Rotate signing key?" });
    await dialog.getByRole("button", { name: "Rotate key" }).click();
    await expect(dialog.getByRole("alert")).toContainText(
      "already holds 5 signing keys",
    );
  });

  test("revokes a retiring key after a confirm, and only retiring keys offer it", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/signing_keys",
      { status: 200, body: listPage([current, retiring]) },
      { status: 200, body: listPage([current]) },
    );
    api.set(`DELETE /v1/signing_keys/${retiring.id}`, { status: 204 });
    await page.goto(settings);
    await hydrated(page);
    await expect(
      section(page).getByRole("button", { name: `Revoke key ${current.id}` }),
    ).toHaveCount(0);
    await section(page)
      .getByRole("button", { name: `Revoke key ${retiring.id}` })
      .click();
    const dialog = page.getByRole("dialog", {
      name: "Revoke this signing key?",
    });
    await expect(
      dialog.getByText("stop working at once", { exact: false }),
    ).toBeVisible();
    await dialog.getByRole("button", { name: "Revoke key" }).click();
    await expect(section(page).getByText(retiring.id)).toHaveCount(0);
    expect(api.sent(`DELETE /v1/signing_keys/${retiring.id}`)).toHaveLength(1);
    await expect(
      section(page).getByRole("button", { name: "Rotate key" }),
    ).toBeFocused();
  });

  test("a viewer sees the table only", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/signing_keys", {
      status: 200,
      body: listPage([current, retiring]),
    });
    await page.goto(settings);
    await expect(section(page).getByText(retiring.id)).toBeVisible();
    await expect(
      section(page).getByRole("button", { name: /Rotate|Revoke/ }),
    ).toHaveCount(0);
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds nothing on the signing keys section and its dialogs in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/signing_keys", {
      status: 200,
      body: listPage([current, retiring]),
    });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(settings);
    await hydrated(page);
    await axe(page);
    await section(page).getByRole("button", { name: "Rotate key" }).click();
    const dialog = page.getByRole("dialog", { name: "Rotate signing key?" });
    await dialog.getByLabel("Revoke the previous key now").check();
    await expect(
      dialog.getByText("Every signed in user", { exact: false }),
    ).toBeVisible();
    await axe(page);
    await page.keyboard.press("Escape");
    await section(page)
      .getByRole("button", { name: `Revoke key ${retiring.id}` })
      .click();
    await expect(
      page.getByRole("dialog", { name: "Revoke this signing key?" }),
    ).toBeVisible();
    await axe(page);
  });
}
