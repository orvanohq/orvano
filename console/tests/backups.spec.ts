import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { Backup, BackupStatus } from "@orvano/management";

import {
  expect,
  page as listPage,
  problem,
  sampleBackupStatus,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, path } from "./helpers";

const settingsPath = path("/settings/");

async function axe(page: Page) {
  const results = await new AxeBuilder({ page })
    .include("#backups")
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
    .analyze();
  expect(
    results.violations.map((v) => ({
      id: v.id,
      nodes: v.nodes.map((n) => n.target),
    })),
  ).toEqual([]);
}

function backup(overrides: Partial<Backup> = {}): Backup {
  return {
    id: "bkp_01jf8k2m4q00000000000000a1",
    kind: "nightly",
    status: "succeeded",
    target: "local",
    created_at: "2026-12-15T02:00:00Z",
    started_at: "2026-12-15T02:00:00Z",
    finished_at: "2026-12-15T02:03:00Z",
    expires_at: "2026-12-22T02:03:00Z",
    total_bytes: 1572864,
    database_bytes: 1048576,
    files_bytes: 524288,
    orvano_version: "0.3.0",
    failure_reason: null,
    requested_by: null,
    restore_command:
      "sudo orvano server restore --backup bkp_01jf8k2m4q00000000000000a1",
    ...overrides,
  };
}

const done = backup();
const failed = backup({
  id: "bkp_01jf8k2m4q00000000000000a0",
  kind: "manual",
  status: "failed",
  created_at: "2026-12-14T09:00:00Z",
  finished_at: "2026-12-14T09:01:00Z",
  expires_at: null,
  total_bytes: null,
  database_bytes: null,
  files_bytes: null,
  failure_reason: "out_of_space",
  restore_command: null,
});

const withBackups: BackupStatus = {
  ...sampleBackupStatus,
  last_succeeded: done,
  last_failed: failed,
};

const section = (page: Page) =>
  page.getByRole("region", { name: "Backups", exact: true });

test.describe("Instance settings, Backups (spec 0092, AC-20)", () => {
  test.beforeEach(async ({ page }) => {
    await page.clock.setFixedTime(new Date("2026-12-15T12:00:00Z"));
  });

  test("shows the settings, the newest backups and the restore command", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/backups/status", { status: 200, body: withBackups });
    api.set("GET /v1/backups", { status: 200, body: listPage([done, failed]) });
    await page.goto(settingsPath);
    await hydrated(page);

    const backups = section(page);
    await expect(backups.getByText("0 2 * * *")).toBeVisible();
    await expect(backups.getByText("/opt/orvano/backups")).toBeVisible();
    await expect(backups.getByText("7 days")).toBeVisible();
    await expect(backups.getByText(/Copy them off the server/)).toBeVisible();
    // The success is newer than the failure, so no failure line.
    await expect(backups.getByText("Last failure")).toHaveCount(0);

    const rows = backups.getByRole("row");
    await expect(rows).toHaveCount(3);
    await expect(rows.nth(1)).toContainText("Nightly");
    await expect(rows.nth(1)).toContainText("Succeeded");
    await expect(rows.nth(1)).toContainText("1.5 MiB");
    await expect(rows.nth(2)).toContainText("Failed");
    await expect(rows.nth(2).getByRole("button")).toHaveCount(0);
    await axe(page);

    const restore = rows.nth(1).getByRole("button", { name: /^Restore from/ });
    await restore.click();
    const dialog = page.getByRole("dialog", { name: "Restore the instance" });
    await expect(dialog).toBeVisible();
    await expect(
      dialog.getByRole("region", { name: "Restore command" }),
    ).toHaveText(done.restore_command!);
    await expect(dialog).toContainText("takes a safety backup");
    await page
      .context()
      .grantPermissions(["clipboard-read", "clipboard-write"]);
    await dialog.getByRole("button", { name: "Copy restore command" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Copied" }),
    ).toHaveCount(1);
    await axe(page);
    await page.keyboard.press("Escape");
    await expect(restore).toBeFocused();
  });

  test("Back up now starts a backup and follows it to its end", async ({
    page,
    api,
  }) => {
    const queued = backup({
      id: "bkp_01jf8k2m4q00000000000000b1",
      kind: "manual",
      status: "queued",
      finished_at: null,
      started_at: null,
      expires_at: null,
      total_bytes: null,
      restore_command: null,
      requested_by: { type: "account", id: signedIn.account.id },
    });
    const finished = backup({
      ...queued,
      status: "succeeded",
      finished_at: "2026-12-15T12:01:00Z",
      total_bytes: 2097152,
      restore_command: `sudo orvano server restore --backup ${queued.id}`,
    });
    api.set(
      "GET /v1/backups/status",
      { status: 200, body: sampleBackupStatus },
      { status: 200, body: { ...sampleBackupStatus, running: queued } },
      {
        status: 200,
        body: { ...sampleBackupStatus, last_succeeded: finished },
      },
    );
    api.set("POST /v1/backups", { status: 201, body: queued });
    api.set(
      `GET /v1/backups/${queued.id}`,
      { status: 200, body: { ...queued, status: "running" } },
      { status: 200, body: finished },
    );
    await page.goto(settingsPath);
    await hydrated(page);

    const backups = section(page);
    await expect(backups.getByText("None yet")).toBeVisible();
    await backups.getByRole("button", { name: "Back up now" }).click();
    await expect(
      backups.getByRole("button", { name: "Backing up…" }),
    ).toBeDisabled();
    await expect(backups.getByText("The backup finished: 2 MiB.")).toBeVisible({
      timeout: 15_000,
    });
    await expect(
      backups.getByRole("button", { name: "Back up now" }),
    ).toBeEnabled();
    expect(api.sent("POST /v1/backups")).toHaveLength(1);
  });

  test("with backups off, Back up now is disabled and the section says why", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/backups/status", {
      status: 200,
      body: { ...sampleBackupStatus, enabled: false, next_run_at: null },
    });
    await page.goto(settingsPath);
    await hydrated(page);

    const backups = section(page);
    await expect(
      backups.getByText(/Backups are off on this server/),
    ).toBeVisible();
    await expect(
      backups.getByRole("button", { name: "Back up now" }),
    ).toBeDisabled();
    await expect(backups.getByText("No backups yet.")).toBeVisible();
    await axe(page);
  });

  test("a failed read says so and Try again reads again", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/backups/status",
      problem(500, "internal.error", "Something went wrong."),
      { status: 200, body: withBackups },
    );
    await page.goto(settingsPath);
    await hydrated(page);

    const backups = section(page);
    await expect(backups.getByRole("alert")).toContainText(
      "Something went wrong.",
    );
    await backups.getByRole("button", { name: "Try again" }).click();
    await expect(backups.getByText("/opt/orvano/backups")).toBeVisible();
  });

  test("someone who is not an admin sees no backups and makes no call", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    await page.goto(settingsPath);
    await hydrated(page);

    await expect(
      page.getByText("Only admins can change instance settings."),
    ).toBeVisible();
    await expect(section(page)).toHaveCount(0);
    expect(api.sent("GET /v1/backups/status")).toHaveLength(0);
  });
});
