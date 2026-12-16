import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { DbBackup, DbRestore } from "@orvano/management";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const backupsPath = projectPath("/project/databases/backups/");

async function axe(page: Page) {
  const results = await new AxeBuilder({ page })
    .include("main")
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
    .analyze();
  expect(
    results.violations.map((v) => ({
      id: v.id,
      nodes: v.nodes.map((n) => n.target),
    })),
  ).toEqual([]);
}

function dbBackup(overrides: Partial<DbBackup> = {}): DbBackup {
  return {
    id: "bkp_01jf8k2m4q00000000000000p1",
    kind: "project",
    status: "succeeded",
    target: "local",
    created_at: "2026-12-15T09:00:00Z",
    started_at: "2026-12-15T09:00:00Z",
    finished_at: "2026-12-15T09:00:30Z",
    expires_at: "2026-12-22T09:00:30Z",
    total_bytes: 1048576,
    database_bytes: 1048576,
    files_bytes: null,
    orvano_version: "0.3.0",
    failure_reason: null,
    requested_by: { type: "account", id: signedIn.account.id },
    schema_matches: true,
    restorable: true,
    ...overrides,
  };
}

const projectBackup = dbBackup();
const nightly = dbBackup({
  id: "bkp_01jf8k2m4q00000000000000n1",
  kind: "nightly",
  created_at: "2026-12-15T02:00:00Z",
  finished_at: "2026-12-15T02:03:00Z",
  total_bytes: null,
  database_bytes: null,
  requested_by: null,
});
const changed = dbBackup({
  id: "bkp_01jf8k2m4q00000000000000c1",
  kind: "nightly",
  created_at: "2026-12-10T02:00:00Z",
  finished_at: "2026-12-10T02:03:00Z",
  total_bytes: null,
  database_bytes: null,
  requested_by: null,
  schema_matches: false,
  restorable: false,
});

const restoreKey = (id: string) => `POST /v1/db/backups/${id}/restore`;

function restore(overrides: Partial<DbRestore> = {}): DbRestore {
  return {
    id: "rst_01jf8k2m4q00000000000000r1",
    backup_id: projectBackup.id,
    safety_backup_id: "bkp_01jf8k2m4q00000000000000s1",
    status: "queued",
    created_at: "2026-12-15T12:00:00Z",
    started_at: null,
    finished_at: null,
    tables: null,
    rows: null,
    failure_reason: null,
    requested_by: signedIn.account.id,
    replaced_tables: ["comments", "posts"],
    ...overrides,
  };
}

const asRole = (role: "viewer" | "developer" | "admin") => ({
  status: 200,
  body: { ...signedIn, role },
});

const rowOf = (page: Page, kind: string | RegExp) =>
  page.getByRole("row").filter({ hasText: kind });

test.describe("Database, Backups (spec 0092, AC-21)", () => {
  test.beforeEach(async ({ page, api }) => {
    await page.clock.setFixedTime(new Date("2026-12-15T12:00:00Z"));
    api.set("GET /v1/db/backups", {
      status: 200,
      body: listPage([projectBackup, nightly, changed]),
    });
  });

  test("lists kind, created, size or Instance backup, expiry and the Schema changed badge", async ({
    page,
  }) => {
    await page.goto(backupsPath);
    await hydrated(page);

    await expect(
      page.getByRole("heading", { level: 1, name: "Backups" }),
    ).toBeVisible();
    const rows = page.getByRole("table").getByRole("row");
    await expect(rows).toHaveCount(4);
    await expect(rows.nth(1)).toContainText("Project");
    await expect(rows.nth(1)).toContainText("1 MiB");
    await expect(rows.nth(1)).toContainText("Dec 22");
    await expect(rows.nth(1)).not.toContainText("Schema changed");
    await expect(rows.nth(2)).toContainText("Nightly");
    await expect(rows.nth(2)).toContainText("Instance backup");
    await expect(rows.nth(3)).toContainText("Schema changed");
    // Project wide since spec 0094 (AC-26): no Tables panel, the rail's Database stays current and the heading's
    // caption leads back to the Databases page.
    await expect(
      page
        .getByRole("navigation", { name: "Project" })
        .getByRole("link", { name: "Database" }),
    ).toHaveAttribute("aria-current", "page");
    await expect(page.getByRole("link", { name: "Databases" })).toHaveAttribute(
      "href",
      /\/console\/project\/databases\/\?project=/,
    );
    await axe(page);
  });

  test("a viewer sees the list only", async ({ page, api }) => {
    api.set("GET /v1/account/session", asRole("viewer"));
    await page.goto(backupsPath);
    await hydrated(page);

    await expect(page.getByRole("table").getByRole("row")).toHaveCount(4);
    await expect(page.getByText(/You have read access/)).toBeVisible();
    await expect(page.getByRole("button", { name: "Back up now" })).toHaveCount(
      0,
    );
    await expect(page.getByRole("button", { name: /^Restore/ })).toHaveCount(0);
    await axe(page);
  });

  test("a developer backs up now and the page follows it to its end, with no Restore", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", asRole("developer"));
    const queued = dbBackup({
      id: "bkp_01jf8k2m4q00000000000000q1",
      status: "queued",
      started_at: null,
      finished_at: null,
      expires_at: null,
      total_bytes: null,
      database_bytes: null,
    });
    const finished = dbBackup({
      ...queued,
      status: "succeeded",
      finished_at: "2026-12-15T12:00:20Z",
      total_bytes: 2097152,
      database_bytes: 2097152,
    });
    api.set("POST /v1/db/backups", { status: 201, body: queued });
    api.set(
      `GET /v1/db/backups/${queued.id}`,
      { status: 200, body: { ...queued, status: "running" } },
      { status: 200, body: finished },
    );
    await page.goto(backupsPath);
    await hydrated(page);

    await expect(page.getByRole("button", { name: /^Restore/ })).toHaveCount(0);
    const listReads = api.sent("GET /v1/db/backups").length;
    await page.getByRole("button", { name: "Back up now" }).click();
    await expect(
      page.getByRole("button", { name: "Backing up…" }),
    ).toBeDisabled();
    await expect(page.getByText("The backup finished: 2 MiB.")).toBeVisible({
      timeout: 15_000,
    });
    await expect(
      page.getByRole("button", { name: "Back up now" }),
    ).toBeEnabled();
    const create = api.sent("POST /v1/db/backups");
    expect(create).toHaveLength(1);
    expect(create[0]!.headers["orvano-project"]).toBe(sampleProject.id);
    // The list reads again once the backup ends.
    await expect
      .poll(() => api.sent("GET /v1/db/backups").length)
      .toBeGreaterThan(listReads);
  });

  test("a refused backup says why", async ({ page, api }) => {
    api.set(
      "POST /v1/db/backups",
      problem(
        409,
        "backup.in_progress",
        "A backup or restore is already running.",
        {
          hint: "Wait for it to end, then try again.",
        },
      ),
    );
    await page.goto(backupsPath);
    await hydrated(page);

    await page.getByRole("button", { name: "Back up now" }).click();
    await expect(page.getByRole("alert")).toContainText(
      "A backup or restore is already running.",
    );
  });

  test("Restore is disabled with its reason when the backup is not restorable", async ({
    page,
  }) => {
    await page.goto(backupsPath);
    await hydrated(page);

    const button = rowOf(page, "Schema changed").getByRole("button", {
      name: /^Restore/,
    });
    await expect(button).toBeDisabled();
    await expect(button).toHaveAccessibleDescription(
      "Your tables changed since this backup, so its rows no longer fit them.",
    );
    await expect(
      rowOf(page, "1 MiB").getByRole("button", { name: /^Restore/ }),
    ).toBeEnabled();
  });

  test("an admin restores after the dry run and the typed name, and sees the result", async ({
    page,
    api,
  }) => {
    const queued = restore();
    api.set(
      restoreKey(projectBackup.id),
      {
        status: 201,
        body: {
          dry_run: true,
          status: 201,
          result: queued,
          effects: {},
        },
      },
      { status: 201, body: queued },
    );
    api.set(
      `GET /v1/db/restores/${queued.id}`,
      { status: 200, body: { ...queued, status: "running" } },
      {
        status: 200,
        body: {
          ...queued,
          status: "succeeded",
          finished_at: "2026-12-15T12:00:40Z",
          tables: 2,
          rows: 1234,
        },
      },
    );
    await page.goto(backupsPath);
    await hydrated(page);

    const opener = rowOf(page, "1 MiB").getByRole("button", {
      name: /^Restore/,
    });
    await opener.click();
    const dialog = page.getByRole("dialog", {
      name: "Restore this project's rows",
    });
    await expect(dialog).toBeVisible();
    const tables = dialog.getByRole("list", {
      name: "Tables whose rows are replaced",
    });
    await expect(tables.getByRole("listitem")).toHaveText([
      "comments",
      "posts",
    ]);
    await expect(dialog).toContainText("first backs up the current rows");
    const dryRun = api.sent(restoreKey(projectBackup.id));
    expect(dryRun).toHaveLength(1);
    expect(dryRun[0]!.headers["orvano-dry-run"]).toBe("true");
    await axe(page);

    const submit = dialog.getByRole("button", { name: "Restore rows" });
    await expect(submit).toBeDisabled();
    const typed = dialog.getByLabel(`Type ${sampleProject.name} to confirm`);
    await typed.fill("recipes");
    await expect(submit).toBeDisabled();
    await typed.fill(sampleProject.name);
    await submit.click();

    await expect(dialog.getByText("The rows are restored.")).toBeVisible({
      timeout: 15_000,
    });
    await expect(dialog).toContainText("1,234");
    await expect(dialog).toContainText("bkp_01jf8k2m4q00000000000000s1");
    const sent = api.sent(restoreKey(projectBackup.id));
    expect(sent).toHaveLength(2);
    expect(sent[1]!.headers["orvano-dry-run"]).toBeUndefined();
    await axe(page);

    // The footer's Close (the corner button has the same name).
    await dialog.getByRole("button", { name: "Close" }).first().click();
    await expect(dialog).toHaveCount(0);
    await expect(opener).toBeFocused();
    await expect(page.getByText("The restore finished.")).toBeVisible();
  });

  test("a failed restore says why in a sentence", async ({ page, api }) => {
    const queued = restore();
    api.set(
      restoreKey(projectBackup.id),
      {
        status: 201,
        body: { dry_run: true, status: 201, result: queued, effects: {} },
      },
      { status: 201, body: queued },
    );
    api.set(`GET /v1/db/restores/${queued.id}`, {
      status: 200,
      body: { ...queued, status: "failed", failure_reason: "load_failed" },
    });
    await page.goto(backupsPath);
    await hydrated(page);

    await rowOf(page, "1 MiB")
      .getByRole("button", { name: /^Restore/ })
      .click();
    const dialog = page.getByRole("dialog");
    await dialog
      .getByLabel(`Type ${sampleProject.name} to confirm`)
      .fill(sampleProject.name);
    await dialog.getByRole("button", { name: "Restore rows" }).click();
    await expect(dialog).toContainText("The restore failed");
    await expect(dialog).toContainText(
      "The backup's rows did not fit your tables, so the restore rolled back and your rows are as they were.",
    );
  });

  test("a refused dry run shows the problem and offers no confirm", async ({
    page,
    api,
  }) => {
    api.set(
      restoreKey(projectBackup.id),
      problem(
        409,
        "db_backup.schema_changed",
        "The tables changed since that backup.",
        {
          hint: "Apply or revert migrations until the tables match that backup.",
        },
      ),
    );
    await page.goto(backupsPath);
    await hydrated(page);

    await rowOf(page, "1 MiB")
      .getByRole("button", { name: /^Restore/ })
      .click();
    const dialog = page.getByRole("dialog");
    await expect(dialog.getByRole("alert")).toContainText(
      "The tables changed since that backup.",
    );
    await expect(
      dialog.getByRole("button", { name: "Restore rows" }),
    ).toHaveCount(0);
  });

  test("with no backups the page says so", async ({ page, api }) => {
    api.set("GET /v1/db/backups", { status: 200, body: listPage([]) });
    await page.goto(backupsPath);
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "No backups yet" }),
    ).toBeVisible();
    await axe(page);
  });
});
