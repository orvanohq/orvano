import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import { expect, page as listPage, test, type ApiMock } from "./fixtures";
import { hydrated, projectPath } from "./helpers";
import {
  alias,
  answerSite,
  domain,
  previewId,
  site,
  siteDeployment,
  sitePath,
} from "./sites";

const base = "/v1/sites/web";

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

/** `web` with a production, a failed Next.js build, an alias and a domain in every list. */
function fill(api: ApiMock) {
  const failed = siteDeployment({
    id: previewId,
    kind: "nextjs",
    production: false,
    status: "failed",
    failure: { reason: "exit_code", exit_code: 1 },
    log_lines: 1,
  });
  answerSite(api, site(), [siteDeployment(), failed]);
  api.set(`GET ${base}/deployments/${previewId}`, {
    status: 200,
    body: failed,
  });
  api.set(`GET ${base}/deployments/${previewId}/logs`, {
    status: 200,
    body: {
      lines: [
        {
          seq: 1,
          stream: "stderr",
          text: "failed",
          at: "2026-12-02T10:00:02Z",
        },
      ],
      next_after: 1,
      done: true,
      truncated: false,
    },
  });
  api.set(`GET ${base}/aliases`, { status: 200, body: listPage([alias()]) });
  api.set("GET /v1/domains", { status: 200, body: listPage([domain()]) });
  api.set(`GET /v1/domains/${domain().domain}`, {
    status: 200,
    body: domain(),
  });
}

const pages = [
  ["list", projectPath("/project/sites/")],
  ["deployments", sitePath()],
  ["previews", sitePath("previews/")],
  ["environment", sitePath("environment/")],
  ["settings", sitePath("settings/")],
  ["domains", projectPath("/project/sites/domains/")],
] as const;

for (const colorScheme of ["light", "dark"] as const) {
  for (const [name, url] of pages) {
    test(`axe finds no WCAG A or AA violations on sites ${name} in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      fill(api);
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(url);
      await hydrated(page);
      await expect(page.locator("html")).toHaveAttribute(
        "data-theme",
        colorScheme,
      );
      await axe(page);
    });
  }

  test(`axe passes the build log sheet, Deploy, New site and the domain sheet in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    fill(api);
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(sitePath("", "web", `&deployment=${previewId}`));
    await hydrated(page);
    await expect(
      page.getByRole("dialog", { name: previewId }).getByText("failed").first(),
    ).toBeVisible();
    await axe(page);
    await page.keyboard.press("Escape");

    await page.getByRole("button", { name: "Deploy", exact: true }).click();
    await expect(
      page.getByRole("dialog", { name: "Deploy web" }),
    ).toBeVisible();
    await axe(page);
    await page.keyboard.press("Escape");

    await page
      .getByRole("navigation", { name: "Sites" })
      .getByRole("button", { name: "New site" })
      .click();
    await expect(page.getByRole("dialog", { name: "New site" })).toBeVisible();
    await axe(page);
    await page.keyboard.press("Escape");

    await page.goto(
      `${projectPath("/project/sites/domains/")}&domain=${domain().domain}`,
    );
    await hydrated(page);
    await expect(
      page.getByRole("dialog", { name: domain().domain }),
    ).toContainText("orvano-verify=abc123");
    await axe(page);
    await page.keyboard.press("Escape");
    await page.getByRole("button", { name: "Add domain" }).click();
    await expect(
      page.getByRole("dialog", { name: "Add domain" }),
    ).toBeVisible();
    await axe(page);
  });
}
