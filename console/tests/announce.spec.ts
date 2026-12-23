import type { Locator, Page } from "@playwright/test";

import type { PageKey } from "../src/router/pages";
import { AxeBuilder } from "./axe";
import { type ApiMock, expect, test } from "./fixtures";
import { hydrated, path, projectPath } from "./helpers";
import {
  answerBucket,
  bucket,
  fileEntry,
  storagePath,
  storedFile,
} from "./storage";
import { openAs, visits } from "./walk";

/**
 * What a screen reader hears when a change is saved (spec 0098, AC-13), one row for each change of G-16; the deletes
 * are in `focus.spec.ts`. Then the accessibility scan of the two dialogs and the page the other suites leave out.
 */

type Row = {
  page: PageKey;
  what: string;
  call: string;
  answer: unknown;
  open?: string;
  act: (dialog: Locator, page: Page) => Promise<void>;
  says: string;
};

const secret = "ork_0123456789abcdefghijklmnopqrstuvwxyz0123456789";
const file = storedFile("cat.png");
const key = {
  id: "key_01jf8k2m4q0000000000000001",
  project_id: "prj_01jf8k2m4q0000000000000000",
  name: "Backend",
  scopes: ["auth.read"],
  secret_hint: "6789",
  status: "live",
  expires_at: null,
  revoked_at: null,
  last_used_at: null,
  rolled_to_id: null,
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
  secret,
};
const save = (dialog: Locator, name = "Save") =>
  dialog.getByRole("button", { name, exact: true }).click();

const rows: Row[] = [
  {
    page: "members",
    what: "a role change",
    call: "PATCH /v1/members/mem_01jf8k2m4q0000000000000001",
    answer: {},
    act: async (_, page) => {
      await page
        .getByRole("combobox", { name: "Role of Grace Hopper" })
        .click();
      await page.getByRole("option", { name: "Developer" }).click();
    },
    says: "Grace Hopper is now a developer.",
  },
  {
    page: "members",
    what: "an invitation",
    call: "POST /v1/invitations",
    answer: {
      id: "inv_01jf8k2m4q0000000000000001",
      email: "lin@example.com",
      role: "developer",
      created_at: "2026-12-10T12:00:00Z",
      expires_at: "2027-12-17T12:00:00Z",
      invited_by: null,
      invite_url: "https://orvano.test/console/invite/#token",
      replaced: false,
      email_sent: false,
    },
    open: "Invite member",
    act: async (dialog) => {
      await dialog.getByLabel("Email", { exact: true }).fill("lin@example.com");
      await dialog.getByRole("button", { name: /^Create|^Invite/ }).click();
    },
    says: "Invite link made for lin@example.com.",
  },
  {
    page: "settingsPlatforms",
    what: "a new platform",
    call: "POST /v1/platforms",
    answer: {},
    open: "Add platform",
    act: async (dialog) => {
      await dialog.getByLabel("Name", { exact: true }).fill("Admin");
      await dialog
        .getByRole("textbox")
        .last()
        .fill("https://admin.example.com");
      await save(dialog, "Add platform");
    },
    says: "Platform added.",
  },
  {
    page: "settingsPlatforms",
    what: "an edited platform",
    call: "PATCH /v1/platforms/plt_01jf8k2m4q0000000000000000",
    answer: {},
    open: "Edit Web app",
    act: async (dialog) => {
      await dialog.getByLabel("Name", { exact: true }).fill("Site");
      await save(dialog);
    },
    says: "Platform saved.",
  },
  {
    page: "settingsApiKeys",
    what: "a new key",
    call: "POST /v1/api_keys",
    answer: key,
    open: "Create API key",
    act: async (dialog) => {
      await dialog.getByLabel("Name", { exact: true }).fill("Backend");
      await dialog.getByRole("button", { name: "Select all" }).click();
      await save(dialog, "Create key");
    },
    says: "API key created.",
  },
  {
    page: "settingsApiKeys",
    what: "a renamed key",
    call: "PATCH /v1/api_keys/key_01jf8k2m4q0000000000000000",
    answer: key,
    open: "Rename Backend",
    act: async (dialog) => {
      await dialog.getByLabel("Name", { exact: true }).fill("Server");
      await save(dialog);
    },
    says: "API key renamed.",
  },
  {
    page: "settingsApiKeys",
    what: "a rolled key",
    call: "POST /v1/api_keys/key_01jf8k2m4q0000000000000000/roll",
    answer: key,
    open: "Roll Backend",
    act: (dialog) => dialog.getByRole("button", { name: /^Roll/ }).click(),
    says: "API key rolled.",
  },
  {
    page: "settingsSigningKeys",
    what: "a rotated signing key",
    call: "POST /v1/signing_keys",
    answer: {},
    open: "Rotate key",
    act: (dialog) => save(dialog, "Rotate key"),
    says: "Signing key rotated.",
  },
  {
    page: "realtime",
    what: "a new room rule",
    call: "POST /v1/realtime/room_rules",
    answer: {},
    open: "Add rule",
    act: async (dialog) => {
      await dialog.getByLabel("Prefix").fill("lobby");
      await dialog.getByRole("button", { name: /^(Add|Save)/ }).click();
    },
    says: "The lobby rule is added.",
  },
  {
    page: "realtime",
    what: "an edited room rule",
    call: "PATCH /v1/realtime/room_rules/chat",
    answer: {},
    open: "Edit chat",
    act: async (dialog) => {
      await dialog.getByLabel("Who may send").fill("");
      await save(dialog);
    },
    says: "The chat rule is saved.",
  },
];

const said = (page: Page) => page.locator("#palette-announcer");

async function show(page: Page, api: ApiMock, name: PageKey) {
  openAs(api, name, "admin");
  await page.goto(visits[name].url);
  await hydrated(page);
}

for (const row of rows) {
  test(`${row.page}: ${row.what} is announced`, async ({ page, api }) => {
    await show(page, api, row.page);
    api.set(row.call, { status: 200, body: row.answer });
    if (row.open) {
      await page
        .getByRole("main")
        .getByRole("button", { name: row.open, exact: true })
        .first()
        .click();
    }
    await row.act(page.getByRole("dialog"), page);
    await expect(said(page)).toHaveText(row.says);
    expect(api.sent(row.call)).toHaveLength(1);
  });
}

test.describe("a file", () => {
  const at = `/v1/storage/buckets/photos/files/${file.id}`;
  test.beforeEach(async ({ page, api }) => {
    answerBucket(api, bucket("photos"), [fileEntry(file)]);
    api.set(`GET ${at}`, { status: 200, body: file });
    await page.goto(storagePath("", `&bucket=photos&file=${file.id}`));
    await hydrated(page);
  });

  test("a saved name is announced", async ({ page, api }) => {
    api.set(`PATCH ${at}`, {
      status: 200,
      body: { ...file, name: "dog.png" },
    });
    await page.getByRole("button", { name: "Edit" }).click();
    const dialog = page.getByRole("dialog", { name: "Edit file" });
    await dialog.getByLabel("Name", { exact: true }).fill("dog.png");
    await save(dialog);
    await expect(said(page)).toHaveText("File saved.");
  });

  test("a delete is announced", async ({ page, api }) => {
    api.set(`DELETE ${at}`, { status: 204, body: null });
    await page
      .getByRole("dialog")
      .getByRole("button", { name: "Delete" })
      .click();
    await save(page.getByRole("dialog", { name: /^Delete/ }), "Delete file");
    await expect(said(page)).toHaveText("cat.png is deleted.");
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test.describe(`axe finds nothing in ${colorScheme}`, () => {
    test.beforeEach(({ page }) =>
      page.emulateMedia({ colorScheme, reducedMotion: "reduce" }),
    );
    const scan = async (page: Page) => {
      const { violations } = await new AxeBuilder({ page })
        .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
        .analyze();
      expect(violations.map((v) => [v.id, v.nodes[0]?.target])).toEqual([]);
    };

    for (const [name, at] of [
      ["New bucket", "/project/storage/"],
      ["New table", "/project/database/"],
    ] as const) {
      test(`on ${name}`, async ({ page, api }) => {
        openAs(api, at.includes("storage") ? "storage" : "database", "admin");
        await page.goto(projectPath(at));
        await hydrated(page);
        await page.getByRole("button", { name }).first().click();
        await expect(page.getByRole("dialog", { name })).toBeVisible();
        await scan(page);
      });
    }

    test("on a page that does not exist", async ({ page }) => {
      await page.goto(path("/nope/"));
      await expect(page.getByRole("heading", { level: 1 })).toHaveCount(1);
      await scan(page);
    });
  });
}
