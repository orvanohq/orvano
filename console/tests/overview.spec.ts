import { readFileSync } from "node:fs";
import { join } from "node:path";

import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";
import type { Project, ProjectUsage } from "@orvano/management";

import { quickStarts } from "../src/overview/snippets";

import {
  emptyUsage,
  expect,
  page as listPage,
  problem,
  sampleProject,
  test,
  usageHours,
  type ApiMock,
} from "./fixtures";
import { hydrated, path, projectPath } from "./helpers";
import { domain } from "./sites";

/** The project Overview and the Projects page cards (spec 0084, AC-11 to AC-20). */
const overviewPath = (query = "") =>
  `${projectPath("/project/overview/")}${query}`;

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

/** A busy day: 18,204 requests, 120 errors, 40 runs with 3 failed, measured users and storage, two issues. */
function busyUsage(window: "24h" | "7d" = "24h"): ProjectUsage {
  const hours = usageHours(window).map((hour, index, all) =>
    index === all.length - 1
      ? {
          ...hour,
          requests: 18_004,
          errors: 110,
          function_runs: 40,
          function_failures: 3,
        }
      : index === all.length - 2
        ? { ...hour, requests: 200, errors: 10 }
        : hour,
  );
  return {
    ...emptyUsage,
    window,
    since: hours[0]!.at,
    hours,
    requests: 18_204,
    errors: 120,
    function_runs: 40,
    function_failures: 3,
    users: { total: 1_204, active: 87 },
    storage: { bytes: 2.4 * 1024 ** 3, files: 312 },
    health: {
      status: "attention",
      issues: [
        { kind: "failing_webhooks", count: 3, requests: null },
        { kind: "error_rate", count: 120, requests: 18_204 },
      ],
    },
    measured_at: "2026-12-14T10:25:00Z",
  };
}

function answerUsage(api: ApiMock, usage: ProjectUsage = busyUsage()) {
  api.set("GET /v1/usage", { status: 200, body: usage });
  api.set("GET /v1/usage?window=7d", { status: 200, body: busyUsage("7d") });
}

async function open(page: Page, query = "") {
  await page.clock.setFixedTime(new Date("2026-12-14T10:30:00Z"));
  await page.goto(overviewPath(query));
  await hydrated(page);
}

const errorsLogs = (service: string) =>
  `/console/project/logs/?project=${sampleProject.id}&range=24h&service=${service}&level=error`;

test.describe("overview page", () => {
  test("shows the project, its health, the five tiles and the Logs links", async ({
    page,
    api,
  }) => {
    answerUsage(api);
    await open(page);
    await expect(page).toHaveTitle("Overview · Orvano");
    await expect(
      page.getByRole("heading", { level: 1, name: sampleProject.name }),
    ).toBeVisible();
    await expect(page.getByText(sampleProject.id).first()).toBeVisible();

    const webhooks = page.getByRole("link", { name: "3 failing webhooks" });
    await expect(webhooks).toHaveAttribute(
      "href",
      `/console/project/webhooks/?project=${sampleProject.id}`,
    );
    await expect(
      page.getByRole("link", {
        name: "High error rate: 0.7% of 18,204 requests in the last two hours",
      }),
    ).toHaveAttribute("href", errorsLogs("api"));

    const requests = page.getByRole("group", { name: "Requests" });
    await expect(requests).toContainText("18.2K");
    await expect(requests).toContainText("Requests, last 24 hours: 18,204");
    const errors = page.getByRole("group", { name: "Errors" });
    await expect(errors).toContainText("0.7% of requests");
    await expect(
      errors.getByRole("link", { name: "View errors in Logs" }),
    ).toHaveAttribute("href", errorsLogs("api"));
    const runs = page.getByRole("group", { name: "Function runs" });
    await expect(runs.getByRole("link", { name: /^3 failed/ })).toHaveAttribute(
      "href",
      errorsLogs("functions"),
    );
    const users = page.getByRole("group", { name: "Users" });
    await expect(users).toContainText("1,204");
    await expect(users).toContainText("87 active in the last 24 hours");
    const storage = page.getByRole("group", { name: "Storage" });
    await expect(storage).toContainText("2.4 GiB");
    await expect(storage).toContainText("312 files");
    expect(api.sent("GET /v1/usage")[0]!.headers["orvano-project"]).toBe(
      sampleProject.id,
    );
  });

  test("the failing domains issue opens the Domains page with only the failing ones (spec 0090, AC-13)", async ({
    page,
    api,
  }) => {
    const usage = busyUsage();
    answerUsage(api, {
      ...usage,
      health: {
        status: "attention",
        issues: [{ kind: "failing_domains", count: 1, requests: null }],
      },
    });
    api.set("GET /v1/domains", {
      status: 200,
      body: {
        data: [
          domain({
            status: "verified",
            active: true,
            verification: {
              ...domain().verification,
              checked_at: "2026-12-14T10:00:00Z",
              result: "record_missing",
              failing_since: "2026-12-13T10:00:00Z",
            },
          }),
          domain({
            id: "dom_01jf8k2m4q0000000000000002",
            domain: "shop.example.com",
            status: "verified",
            active: true,
          }),
        ],
        next_cursor: null,
      },
    });
    await open(page);
    const link = page.getByRole("link", { name: "1 failing custom domain" });
    await expect(link).toHaveAttribute(
      "href",
      `/console/project/sites/domains/?project=${sampleProject.id}&filter=failing`,
    );
    await link.click();
    await expect(
      page.getByRole("heading", { level: 1, name: "Custom domains" }),
    ).toBeVisible();
    await expect(
      page.getByText("Showing only verified domains whose checks are failing."),
    ).toBeVisible();
    const table = page.getByRole("table");
    await expect(
      table.getByRole("button", { name: "www.example.com" }),
    ).toBeVisible();
    await expect(table).toContainText("Verified, checks failing since");
    await expect(table.getByText("shop.example.com")).toHaveCount(0);
  });

  test("the chart has bars and a hidden table with the same rows", async ({
    page,
    api,
  }) => {
    answerUsage(api);
    await open(page);
    const bars = page.getByRole("group", { name: "Bars, one per hour" });
    await expect(bars.getByRole("img")).toHaveCount(24);
    const table = page.getByRole("table", {
      name: "Requests and errors by hour, last 24 hours",
    });
    await expect(table.getByRole("row")).toHaveCount(25);
    await expect(table.getByRole("row").last()).toContainText("18,004");
    await expect(table.getByRole("row").last()).toContainText("110");

    // One tab stop, the newest bar; the arrow keys move between bars.
    await expect(bars.locator('[tabindex="0"]')).toHaveCount(1);
    await bars.getByRole("img").last().focus();
    await expect(page.getByText("18,004 requests, 110 errors")).toBeVisible();
    await page.keyboard.press("ArrowLeft");
    await expect(bars.getByRole("img").nth(22)).toBeFocused();
    await page.keyboard.press("Home");
    await expect(bars.getByRole("img").first()).toBeFocused();
    await expect(bars.locator('[tabindex="0"]')).toHaveCount(1);
  });

  test("the 7 day window lives in the address and names its partial days", async ({
    page,
    api,
  }) => {
    answerUsage(api);
    await open(page);
    await page.getByRole("button", { name: "Last 7 days" }).click();
    await expect(page).toHaveURL(/window=7d/);
    await expect(
      page.getByRole("button", { name: "Last 7 days" }),
    ).toHaveAttribute("aria-pressed", "true");
    const table = page.getByRole("table", {
      name: "Requests and errors by day, last 7 days",
    });
    // 168 hours from 11:00 UTC seven days ago: 8 local days, the first and last in part.
    await expect(table.getByRole("row")).toHaveCount(9);
    await expect(table.getByRole("row").nth(1)).toContainText(
      "(part of the day)",
    );
    await expect(table.getByRole("row").last()).toContainText(
      "(part of the day)",
    );
    await expect(
      page.getByRole("link", {
        name: "View the last 24 hours of errors in Logs",
      }),
    ).toHaveAttribute("href", errorsLogs("api"));

    await page.getByRole("button", { name: "Last 24 hours" }).click();
    await expect(page).not.toHaveURL(/window=/);
  });

  test("keeps the previous figures while another window loads", async ({
    page,
    api,
  }) => {
    answerUsage(api);
    let release: () => void = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    await page.route("**/v1/usage?window=7d", async (route) => {
      await held;
      await route.fallback();
    });
    await open(page);
    await page.getByRole("button", { name: "Last 7 days" }).click();
    await expect(page.getByRole("group", { name: "Requests" })).toContainText(
      "18.2K",
    );
    await expect(page.getByText("Loading the usage")).toHaveCount(0);
    release();
    await expect(
      page.getByRole("table", { name: /by day, last 7 days/ }),
    ).toBeAttached();
  });

  test("another project starts from loading, never with the last project's figures", async ({
    page,
    api,
  }) => {
    const staging: Project = {
      ...sampleProject,
      id: "prj_01jf8k2m4q00000000000000st",
      name: "recipes-staging",
    };
    api.set("GET /v1/projects", {
      status: 200,
      body: listPage([sampleProject, staging]),
    });
    api.set(`GET /v1/projects/${staging.id}`, { status: 200, body: staging });
    answerUsage(api);
    let release: () => void = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    await page.route(
      (url) => url.pathname === "/v1/usage",
      async (route) => {
        if (route.request().headers()["orvano-project"] === staging.id) {
          await held;
        }
        await route.fallback();
      },
    );
    // Staging is already known (its Database page was open), so the switch keeps the Overview mounted.
    await page.clock.setFixedTime(new Date("2026-12-14T10:30:00Z"));
    await page.goto(path(`/project/database/?project=${staging.id}`));
    await hydrated(page);
    await page
      .getByRole("button", { name: "recipes-staging, switch project" })
      .click();
    await page.getByRole("combobox", { name: "Search projects" }).fill("prod");
    await page.keyboard.press("Enter");
    await page
      .getByRole("navigation", { name: "Project" })
      .getByRole("link", { name: "Overview" })
      .click();
    await expect(page.getByRole("group", { name: "Requests" })).toContainText(
      "18.2K",
    );

    await page
      .getByRole("button", { name: "recipes-prod, switch project" })
      .click();
    await page.getByRole("combobox", { name: "Search projects" }).fill("stag");
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL(
      new RegExp(`/console/project/overview/\\?project=${staging.id}$`),
    );
    await expect(
      page.getByRole("heading", { level: 1, name: "recipes-staging" }),
    ).toBeVisible();
    await expect(page.getByText("Loading the usage")).toBeVisible();
    await expect(page.getByRole("group", { name: "Requests" })).toHaveCount(0);
    release();
    await expect(page.getByRole("group", { name: "Requests" })).toContainText(
      "18.2K",
    );
  });

  test("an unknown window is dropped with a notice", async ({ page, api }) => {
    answerUsage(api);
    await open(page, "&window=30d");
    await expect(
      page.getByText(
        "The page address had a window the page cannot use, so it shows the last 24 hours.",
      ),
    ).toBeVisible();
    expect(api.sent("GET /v1/usage")[0]!.search).toBe("?window=24h");
  });

  test("a new project shows zeros, not counted yet and an empty chart", async ({
    page,
  }) => {
    await open(page);
    await expect(page.getByText("Healthy", { exact: true })).toBeVisible();
    await expect(
      page.getByText("Webhooks and domains not checked yet."),
    ).toBeVisible();
    await expect(
      page.getByRole("group", { name: "Users" }).getByText("Not counted yet"),
    ).toBeVisible();
    await expect(
      page.getByRole("group", { name: "Storage" }).getByText("Not counted yet"),
    ).toBeVisible();
    await expect(
      page.getByText("No requests in this window yet."),
    ).toBeVisible();
    await expect(page.getByRole("link", { name: /in Logs/ })).toHaveCount(0);
  });

  test("a failed read offers Try again", async ({ page, api }) => {
    api.set(
      "GET /v1/usage",
      problem(500, "internal.error", "Something went wrong."),
      { status: 200, body: busyUsage() },
    );
    await open(page);
    await page.getByRole("button", { name: "Try again" }).click();
    await expect(page.getByRole("group", { name: "Requests" })).toContainText(
      "18.2K",
    );
  });

  test("quick start fills the server address and project ID, and keeps the tab", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/platforms", {
      status: 200,
      body: listPage([
        {
          id: "plt_01jf8k2m4q0000000000000000",
          project_id: sampleProject.id,
          type: "web",
          name: "Web",
          identifier: "https://app.example.com",
          created_at: "2026-12-01T10:00:00.000000Z",
          updated_at: "2026-12-01T10:00:00.000000Z",
        },
      ]),
    });
    await open(page);
    await expect(
      page.getByText(/Add your app as a platform first/),
    ).toHaveCount(0);
    const flutter = page.getByRole("region", { name: "Flutter setup" });
    await expect(flutter).toContainText(
      "endpoint: 'https://orvano.example.com',",
    );
    await expect(flutter).toContainText(`project: '${sampleProject.id}',`);

    await page.getByRole("tab", { name: "Next.js" }).click();
    await expect(
      page.getByRole("region", { name: "Next.js settings" }),
    ).toContainText(`NEXT_PUBLIC_ORVANO_PROJECT=${sampleProject.id}`);
    await page.reload();
    await hydrated(page);
    await expect(page.getByRole("tab", { name: "Next.js" })).toHaveAttribute(
      "aria-selected",
      "true",
    );

    await page.getByRole("tab", { name: "TypeScript" }).click();
    const ts = page.getByRole("region", { name: "TypeScript setup" });
    await expect(ts).toContainText('url: "https://orvano.example.com",');
    await expect(ts).not.toContainText("ork_");
    await expect(
      page.getByRole("link", { name: "Full guide for TypeScript" }),
    ).toHaveAttribute("href", "https://orvano.dev/docs/sdks/typescript/");
    // The Connect your AI card ends the page (AC-17).
    await expect(
      page.getByRole("heading", { name: "Connect your AI" }),
    ).toBeVisible();
  });

  test("without a platform the quick start opens with a note", async ({
    page,
  }) => {
    await open(page);
    await expect(
      page.getByText(
        "Add your app as a platform first: browsers and apps reach Orvano only from a registered platform.",
      ),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "Open Settings, Platforms" }),
    ).toHaveAttribute(
      "href",
      `/console/project/settings/platforms/?project=${sampleProject.id}`,
    );
  });

  test("every install text is its docs page's own fenced block", () => {
    for (const start of quickStarts) {
      const docs = readFileSync(
        join(
          import.meta.dirname,
          "..",
          "..",
          "website",
          "src",
          "content",
          "docs",
          "docs",
          "sdks",
          start.docsFile,
        ),
        "utf8",
      );
      const blocks = [...docs.matchAll(/```[^\n]*\n([\s\S]*?)\n```/g)].map(
        (match) => match[1],
      );
      expect(blocks, `${start.name} install`).toContain(start.install.text);
    }
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`passes axe in the ${colorScheme} theme`, async ({ page, api }) => {
      answerUsage(api);
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await open(page);
      await expect(page.getByRole("group", { name: "Requests" })).toBeVisible();
      await axe(page);
    });
  }
});

test.describe("projects page cards", () => {
  const second: Project = {
    ...sampleProject,
    id: "prj_01jf8k2m4q0000000000000001",
    name: "recipes-dev",
  };

  test("show health and three figures from one usage read, and open Overview", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/projects", {
      status: 200,
      body: listPage([sampleProject, second]),
    });
    api.set("GET /v1/usage/projects", {
      status: 200,
      body: {
        data: [
          {
            project_id: sampleProject.id,
            requests: 18_204,
            errors: 12,
            users_total: 1_204,
            storage_bytes: 2.4 * 1024 ** 3,
            health: { status: "healthy", issues: [] },
            measured_at: "2026-12-14T10:25:00Z",
          },
          {
            project_id: second.id,
            requests: 890,
            errors: 0,
            users_total: null,
            storage_bytes: null,
            health: {
              status: "attention",
              issues: [
                { kind: "failing_webhooks", count: 3, requests: null },
                { kind: "failing_domains", count: 1, requests: null },
              ],
            },
            measured_at: null,
          },
        ],
      },
    });
    await page.goto(path("/"));
    await hydrated(page);
    const cards = page
      .getByRole("list", { name: "Projects" })
      .getByRole("listitem");
    await expect(cards.first()).toContainText("Healthy");
    await expect(cards.first()).toContainText("18.2K");
    await expect(cards.first()).toContainText("1,204");
    await expect(cards.first()).toContainText("2.4 GiB");
    await expect(cards.first().getByRole("link")).toHaveAttribute(
      "href",
      `/console/project/overview/?project=${sampleProject.id}`,
    );
    await expect(cards.nth(1)).toContainText("3 failing webhooks and 1 more");
    await expect(cards.nth(1)).toContainText("not counted yet");

    const sent = api.sent("GET /v1/usage/projects");
    expect(sent).toHaveLength(1);
    expect(new URLSearchParams(sent[0]!.search).get("project_ids")).toBe(
      `${sampleProject.id},${second.id}`,
    );
    await axe(page);
  });

  test("say Usage unavailable when the read fails", async ({ page, api }) => {
    api.set(
      "GET /v1/usage/projects",
      problem(500, "internal.error", "Something went wrong."),
    );
    await page.goto(path("/"));
    await hydrated(page);
    const card = page
      .getByRole("list", { name: "Projects" })
      .getByRole("listitem")
      .first();
    await expect(card.getByText("Usage unavailable")).toBeVisible();
    await expect(card.getByRole("link")).toHaveText(sampleProject.name);
  });
});
