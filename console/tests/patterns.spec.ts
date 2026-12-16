import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import {
  adminMember,
  expect,
  page as listPage,
  problem,
  sampleSchema,
  test,
} from "./fixtures";
import { answerFunction, functionPath } from "./functions";
import { hydrated, path, projectPath } from "./helpers";
import { logsPath } from "./logs";

/** The shared patterns of spec 0074 PR 3: one tab strip, one time format, shared states, page and dialog widths. */

const now = new Date("2026-12-14T12:00:00Z");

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

test.describe("one time format (AC-26)", () => {
  test.beforeEach(async ({ page, api }) => {
    await page.clock.install({ time: now });
    api.set("GET /v1/members", {
      status: 200,
      body: listPage([
        { ...adminMember, last_seen_at: "2026-12-14T11:57:00.000000Z" },
        {
          ...adminMember,
          id: "mem_01jf8k2m4q0000000000000009",
          account_id: "acc_01jf8k2m4q0000000000000009",
          email: "old@example.com",
          name: "Old Timer",
          created_at: "2025-03-04T08:05:00.000000Z",
          last_seen_at: null,
        },
      ]),
    });
  });

  test("relative under a day, a short 24 hour date after, the year only when it is not this one", async ({
    page,
  }) => {
    await page.goto(path("/members/"));
    await hydrated(page);
    const ada = page.getByRole("row", { name: /Ada Lovelace/ });
    await expect(ada.getByRole("cell").nth(3)).toHaveText("Dec 1, 10:00");
    await expect(ada.getByRole("cell").nth(4)).toHaveText("3 minutes ago");
    const old = page.getByRole("row", { name: /Old Timer/ });
    await expect(old.getByRole("cell").nth(3)).toHaveText("Mar 4, 2025, 08:05");
    await expect(old.getByRole("cell").nth(4)).toHaveText("Never");

    const joined = ada.locator("time").first();
    await expect(joined).toHaveAttribute(
      "datetime",
      "2026-12-01T10:00:00.000Z",
    );
    await expect(joined).toHaveClass(/tabular-nums/);
  });

  test("the ISO tooltip opens from the keyboard inside a table, and the text follows the clock", async ({
    page,
  }) => {
    await page.goto(path("/members/"));
    await hydrated(page);
    const lastSeen = page
      .getByRole("row", { name: /Ada Lovelace/ })
      .locator("time")
      .nth(1);
    await lastSeen.focus();
    await expect(page.getByRole("tooltip")).toHaveText(
      "2026-12-14T11:57:00.000Z",
    );
    await page.clock.runFor(2 * 60_000);
    await expect(lastSeen).toHaveText("5 minutes ago");
  });
});

test.describe("one tab strip (AC-25)", () => {
  test("links with aria-current and no More menu on a wide screen", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    await page.goto(functionPath("runs/"));
    await hydrated(page);
    const strip = page.getByRole("navigation", { name: "Function pages" });
    await expect(strip.getByRole("link", { name: "Runs" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    await expect(
      strip.getByRole("link", { name: "Deployments" }),
    ).not.toHaveAttribute("aria-current");
    await expect(strip.getByRole("button", { name: "More" })).toHaveCount(0);
  });

  test("below 640px the current tab scrolls into view and More lists the hidden ones", async ({
    page,
    api,
  }) => {
    await page.setViewportSize({ width: 390, height: 800 });
    answerFunction(api);
    await page.goto(functionPath("settings/"));
    await hydrated(page);
    const strip = page.getByRole("navigation", { name: "Function pages" });
    await expect(strip.getByRole("link", { name: "Settings" })).toBeInViewport({
      ratio: 0.99,
    });
    await strip.getByRole("button", { name: "More" }).click();
    const menu = page.getByRole("menu");
    await expect(
      menu.getByRole("menuitem", { name: "Deployments" }),
    ).toBeVisible();
    await menu.getByRole("menuitem", { name: "Deployments" }).click();
    await expect(page).toHaveURL(/\/project\/functions\/\?/);
    await expect(
      strip.getByRole("link", { name: "Deployments" }),
    ).toHaveAttribute("aria-current", "page");
  });

  test("Logs' Search and Live are a toggle group, the chosen one never the brand fill", async ({
    page,
  }) => {
    await page.goto(logsPath());
    await hydrated(page);
    const mode = page.getByRole("group", { name: "Mode" });
    const search = mode.getByRole("button", { name: "Search" });
    const live = mode.getByRole("button", { name: "Live" });
    await expect(search).toHaveAttribute("aria-pressed", "true");
    await expect(live).toHaveAttribute("aria-pressed", "false");
    await live.click();
    await expect(live).toHaveAttribute("aria-pressed", "true");
    await expect(live).toHaveClass(/bg-surface/);
    await expect(live).not.toHaveClass(/bg-primary/);
  });
});

test.describe("shared states (AC-27)", () => {
  test("a load failure says why and Try again loads again", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/members",
      problem(503, "server.unavailable", "Orvano is starting.", {
        hint: "Wait a moment.",
      }),
      { status: 200, body: listPage([adminMember]) },
    );
    await page.goto(path("/members/"));
    await hydrated(page);
    const alert = page
      .getByRole("alert")
      .filter({ hasText: "Orvano is starting." });
    await expect(alert).toContainText("Wait a moment.");
    await alert.getByRole("button", { name: "Try again" }).click();
    await expect(page.getByRole("row", { name: /Ada Lovelace/ })).toBeVisible();
  });

  test("a table loads behind a labelled status, a panel fails with Try again", async ({
    page,
    api,
  }) => {
    await page.route("**/v1/members**", async (route) => {
      await new Promise((resolve) => setTimeout(resolve, 1_000));
      await route.fallback();
    });
    await page.goto(path("/members/"));
    await expect(
      page.getByRole("status").filter({ hasText: "Loading members" }),
    ).toBeVisible();

    api.set(
      "GET /v1/db/default/schema",
      problem(500, "server.error", "The schema could not be read."),
      { status: 200, body: sampleSchema },
    );
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    const panel = page.getByRole("navigation", { name: "Tables" });
    await panel.getByRole("button", { name: "Try again" }).click();
    await expect(panel.getByRole("link", { name: "posts" })).toBeVisible();
  });
});

test.describe("page and dialog widths (AC-28)", () => {
  test.beforeEach(async ({ page }) => {
    await page.setViewportSize({ width: 1920, height: 1000 });
  });

  test("a list page takes the width, a settings page stops at 1280px", async ({
    page,
  }) => {
    await page.goto(logsPath());
    await hydrated(page);
    const logs = page.locator('main [data-width="full"]');
    expect((await logs.boundingBox())!.width).toBeGreaterThan(1300);

    await page.goto(path("/members/"));
    await hydrated(page);
    const members = page.locator('main [data-width="form"]');
    expect((await members.boundingBox())!.width).toBeLessThanOrEqual(1280);
  });

  test("dialogs come in the four sizes", async ({ page, api }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
    await page.goto(projectPath("/project/database/"));
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Tables" })
      .getByRole("button", { name: "New table" })
      .click();
    expect((await page.getByRole("dialog").boundingBox())!.width).toBe(768);
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test.describe(`axe in ${colorScheme} (AC-29)`, () => {
    test.beforeEach(async ({ page }) => {
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    });

    test("the tab strip with More open, on a phone", async ({ page, api }) => {
      await page.setViewportSize({ width: 390, height: 800 });
      answerFunction(api);
      await page.goto(functionPath("settings/"));
      await hydrated(page);
      await page
        .getByRole("navigation", { name: "Function pages" })
        .getByRole("button", { name: "More" })
        .click();
      await expect(page.getByRole("menu")).toBeVisible();
      await axe(page);
    });

    test("the Logs mode toggle, a time tooltip and a load error", async ({
      page,
      api,
    }) => {
      await page.goto(logsPath());
      await hydrated(page);
      await page
        .getByRole("group", { name: "Mode" })
        .getByRole("button", { name: "Search" })
        .focus();
      await axe(page);

      api.set("GET /v1/members", {
        status: 200,
        body: listPage([adminMember]),
      });
      api.set("GET /v1/invitations", problem(500, "server.error", "Broken."));
      await page.goto(path("/members/"));
      await hydrated(page);
      await page
        .getByRole("row", { name: /Ada Lovelace/ })
        .locator("time")
        .first()
        .focus();
      await expect(page.getByRole("tooltip")).toBeVisible();
      await axe(page);
    });
  });
}
