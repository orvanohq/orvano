import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type {
  RealtimeInspectorEvent,
  RealtimeInspectorPage,
  RealtimeInspectorSession,
} from "@orvano/management";

import {
  expect,
  problem,
  sampleProject,
  signedIn,
  test,
  zeroStats,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const realtime = projectPath("/project/realtime/");
const Open = "POST /v1/realtime/inspector";
const Read = "GET /v1/realtime/inspector/events";

const session: RealtimeInspectorSession = {
  cursor: "ins_first",
  opened_at: "2026-12-10T12:00:00.000000Z",
  expires_at: "2026-12-10T13:00:00.000000Z",
  poll_interval_ms: 100,
  max_events: 100,
};

function rowId(n: number) {
  return `0193b1f2-0000-7000-8000-${String(n).padStart(12, "0")}`;
}

function rowEvent(n: number, type = "db.row.created"): RealtimeInspectorEvent {
  const id = rowId(n);
  return {
    id: `evt_${String(n).padStart(26, "0")}`,
    type,
    topic: `db.default.notes.${type.split(".")[2]}`,
    occurred_at: `2026-12-10T12:00:${String(n % 60).padStart(2, "0")}.123000Z`,
    channels: ["db.default.notes", `db.default.notes.${id}`],
    data: { table: "notes", row: { id, title: `note ${n}` } },
  };
}

function read(
  events: RealtimeInspectorEvent[],
  extra: Partial<RealtimeInspectorPage> = {},
) {
  return {
    status: 200,
    body: {
      events,
      cursor: `ins_after_${events.length}`,
      caught_up: true,
      gap: false,
      ...extra,
    },
  };
}

const idle = read([]);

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

const connections = (page: Page) =>
  page.getByRole("region", { name: "Connections" });
const live = (page: Page) => page.getByRole("region", { name: "Live events" });

test.describe("realtime, connections (spec 0050, AC-12)", () => {
  test("shows the counts by caller kind and counts again", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/realtime/stats",
      {
        status: 200,
        body: {
          ...zeroStats,
          connections: 7,
          callers: { users: 3, guests: 2, api_keys: 1, agents: 1 },
          subscriptions: 12,
          presence_members: 4,
        },
      },
      { status: 200, body: { ...zeroStats, connections: 8 } },
    );
    await page.goto(realtime);
    await hydrated(page);
    const s = connections(page);
    for (const [label, value] of [
      ["Connections", "7"],
      ["Users", "3"],
      ["Guests", "2"],
      ["API keys", "1"],
      ["Agents", "1"],
      ["Subscriptions", "12"],
      ["Presence members", "4"],
    ] as const) {
      await expect(
        s.getByRole("term").filter({ hasText: new RegExp(`^${label}$`) }),
      ).toBeVisible();
      await expect(
        s
          .locator("div", { has: page.getByText(label, { exact: true }) })
          .last()
          .getByRole("definition"),
      ).toHaveText(value);
    }
    await expect(
      s.getByText(/Counted on the server that answered/),
    ).toBeVisible();
    expect(
      api.sent("GET /v1/realtime/stats")[0]!.headers["orvano-project"],
    ).toBe(sampleProject.id);

    // Every 5 seconds while visible.
    await expect(
      s
        .locator("div", { has: page.getByText("Connections", { exact: true }) })
        .last()
        .getByRole("definition"),
    ).toHaveText("8", { timeout: 8_000 });
  });

  test("a failed count offers a retry", async ({ page, api }) => {
    api.set(
      "GET /v1/realtime/stats",
      problem(500, "internal.error", "Something broke."),
    );
    await page.goto(realtime);
    await hydrated(page);
    await expect(
      connections(page).getByRole("button", { name: /Try again|Retry/ }),
    ).toBeVisible();
  });
});

test.describe("realtime, live events (spec 0050, AC-13, AC-14)", () => {
  test("a viewer gets a note and no control", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.emulateMedia({ reducedMotion: "reduce" });
    await page.goto(realtime);
    await hydrated(page);
    await expect(
      live(page).getByText("Live events need the developer role."),
    ).toBeVisible();
    await expect(live(page).getByRole("button")).toHaveCount(0);
    await axe(page);
    expect(api.sent(Open)).toHaveLength(0);
  });

  test("start reads events newest first, pause freezes, resume shows the gap, clear and stop", async ({
    page,
    api,
  }) => {
    api.set(Open, { status: 200, body: session });
    api.set(Read, read([rowEvent(1), rowEvent(2)]), idle);
    await page.goto(realtime);
    await hydrated(page);
    const s = live(page);
    await s.getByRole("button", { name: "Start" }).click();
    await expect(s.getByRole("status")).toHaveText("Live");
    const rows = s.getByRole("row");
    await expect(rows.nth(1)).toContainText("db.default.notes");
    await expect(rows.nth(1)).toContainText(rowId(2));
    await expect(rows.nth(2)).toContainText(rowId(1));
    expect(api.sent(Open)[0]!.headers["orvano-project"]).toBe(sampleProject.id);
    const first = api.sent(Read)[0]!;
    expect(first.search).toBe("?cursor=ins_first");

    // Pause: no more reads, the list stays.
    await s.getByRole("button", { name: "Pause" }).click();
    await expect(s.getByRole("status")).toHaveText("Paused");
    const reads = api.sent(Read).length;
    await page.waitForTimeout(400);
    expect(api.sent(Read)).toHaveLength(reads);
    await expect(rows).toHaveCount(3);

    // Resume from the cursor: a gap shows the divider.
    api.set(Read, read([rowEvent(3)], { gap: true }), idle);
    await s.getByRole("button", { name: "Resume" }).click();
    await expect(
      s.getByText(
        "Events were skipped while the inspector was paused or behind",
      ),
    ).toBeVisible();
    await expect(rows.nth(1)).toContainText(rowId(3));
    expect(api.sent(Read)[reads]!.search).toMatch(/^\?cursor=ins_after_\d$/);

    await s.getByRole("button", { name: "Clear" }).click();
    await expect(s.getByRole("table")).toHaveCount(0);
    await expect(s.getByText("Waiting for events.")).toBeVisible();

    await s.getByRole("button", { name: "Stop" }).click();
    await expect(s.getByRole("status")).toHaveText("Stopped");
    await expect(s.getByRole("button", { name: "Start again" })).toBeVisible();
  });

  test("filters check the channel, apply on submit and clear the list", async ({
    page,
    api,
  }) => {
    api.set(Open, { status: 200, body: session });
    api.set(Read, read([rowEvent(1)]), idle);
    await page.goto(realtime);
    await hydrated(page);
    const s = live(page);
    await s.getByRole("button", { name: "Start" }).click();
    await expect(s.getByRole("row")).toHaveCount(2);

    await s.getByLabel("Channel").fill("presence.doc");
    await s.getByRole("button", { name: "Apply" }).click();
    await expect(
      s.getByText("Presence and broadcast rooms are not stored"),
    ).toBeVisible();
    await expect(s.getByLabel("Channel")).toHaveAttribute(
      "aria-invalid",
      "true",
    );

    // The channel grammar of the socket (spec 0042), checked before anything is sent.
    for (const bad of [
      "db.Notes",
      "db.notes",
      "db.default.notes.not-a-uuid",
      "storage.",
      "accounts",
    ]) {
      await s.getByLabel("Channel").fill(bad);
      await s.getByRole("button", { name: "Apply" }).click();
      await expect(s.getByLabel("Channel")).toHaveAttribute(
        "aria-invalid",
        "true",
      );
    }
    for (const good of [
      "account",
      "storage.photos",
      "db.default.notes.0193b1f2-0000-7000-8000-000000000001",
    ]) {
      await s.getByLabel("Channel").fill(good);
      await s.getByRole("button", { name: "Apply" }).click();
      await expect(s.getByLabel("Channel")).not.toHaveAttribute("aria-invalid");
    }

    await s.getByLabel("Channel").fill("db.default.notes");
    await s.getByLabel("Events", { exact: true }).click();
    await page.getByRole("option", { name: "Deleted" }).click();
    await s.getByRole("button", { name: "Apply" }).click();
    await expect(s.getByRole("table")).toHaveCount(0);
    await expect
      .poll(() =>
        api
          .sent(Read)
          .some(
            (r) =>
              r.search.includes("channel=db.default.notes") &&
              r.search.includes("types=db.row.deleted%2Cstorage.file.deleted"),
          ),
      )
      .toBe(true);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`an event opens a sheet with its data, and axe finds nothing live, paused or in the sheet in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set(Open, { status: 200, body: session });
      api.set(Read, read([rowEvent(1)]), idle);
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(realtime);
      await hydrated(page);
      const s = live(page);
      await s.getByRole("button", { name: "Start" }).click();
      await expect(s.getByRole("row")).toHaveCount(2);
      await axe(page);

      const show = s.getByRole("button", {
        name: /^Show db\.row\.created at /,
      });
      await show.click();
      const sheet = page.getByRole("dialog", { name: "db.row.created" });
      await expect(sheet).toBeVisible();
      await expect(sheet.getByLabel("Event data")).toContainText(
        '"title": "note 1"',
      );
      await axe(page);
      await page.keyboard.press("Escape");
      await expect(sheet).toBeHidden();
      await expect(show).toBeFocused();

      await s.getByRole("button", { name: "Pause" }).click();
      await expect(s.getByRole("status")).toHaveText("Paused");
      await axe(page);
    });
  }

  test("reading waits while the tab is hidden and goes on when it is visible", async ({
    page,
    api,
  }) => {
    api.set(Open, { status: 200, body: session });
    api.set(Read, idle);
    await page.goto(realtime);
    await hydrated(page);
    await live(page).getByRole("button", { name: "Start" }).click();
    await expect.poll(() => api.sent(Read).length).toBeGreaterThan(1);

    const setHidden = (hidden: boolean) =>
      page.evaluate((value) => {
        Object.defineProperty(document, "hidden", {
          configurable: true,
          get: () => value,
        });
        document.dispatchEvent(new Event("visibilitychange"));
      }, hidden);
    await setHidden(true);
    // One read may already be on its way.
    await page.waitForTimeout(250);
    const reads = api.sent(Read).length;
    await page.waitForTimeout(600);
    expect(api.sent(Read)).toHaveLength(reads);

    await setHidden(false);
    await expect.poll(() => api.sent(Read).length).toBeGreaterThan(reads);
  });

  test("keeps the newest 500 and says so", async ({ page, api }) => {
    api.set(Open, { status: 200, body: session });
    api.set(
      Read,
      read(Array.from({ length: 501 }, (_, i) => rowEvent(i + 1))),
      idle,
    );
    await page.goto(realtime);
    await hydrated(page);
    await live(page).getByRole("button", { name: "Start" }).click();
    await expect(
      live(page).getByText("Showing the newest 500 events."),
    ).toBeVisible();
    await expect(live(page).getByRole("row")).toHaveCount(501);
    // The list scrolls in its own box under one landmark named apart from the section.
    await expect(
      page.getByRole("region", { name: "Live events", exact: true }),
    ).toHaveCount(1);
    const list = live(page).getByRole("region", {
      name: "Events, newest first",
    });
    expect(await list.evaluate((el) => el.scrollHeight > el.clientHeight)).toBe(
      true,
    );
  });

  test("busy waits and retries, and an expired inspector offers Start again", async ({
    page,
    api,
  }) => {
    api.set(Open, { status: 200, body: session });
    api.set(
      Read,
      problem(
        503,
        "realtime.inspector_busy",
        "Busy.",
        {},
        { "Retry-After": "1" },
      ),
      read([rowEvent(1)]),
      problem(410, "realtime.inspector_expired", "Expired."),
    );
    await page.goto(realtime);
    await hydrated(page);
    const s = live(page);
    await s.getByRole("button", { name: "Start" }).click();
    await expect(s.getByRole("status")).toContainText("Busy");
    await expect(s.getByRole("row")).toHaveCount(2, { timeout: 5_000 });
    await expect(
      s.getByText("The inspector stopped after an hour."),
    ).toBeVisible();
    await expect(s.getByRole("status")).toHaveText("Expired");
    await expect(s.getByRole("button", { name: "Start again" })).toBeVisible();
  });
});
