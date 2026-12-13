import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import { expect, page as listPage, test, type ApiMock } from "./fixtures";
import {
  answerFunction,
  build,
  buildId,
  deployment,
  fnInfo,
  functionPath,
  logEntry,
  run,
  runDetail,
  runId,
  trigger,
} from "./functions";
import { hydrated, projectPath } from "./helpers";

const base = "/v1/functions/hello";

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

/** `hello` with a build, a deployment, a run, a log entry and a trigger in every list. */
function fill(api: ApiMock) {
  answerFunction(api, fnInfo({ invoke: ["users"] }));
  api.set(`GET ${base}/builds`, {
    status: 200,
    body: listPage([
      build(),
      build({
        id: "bld_01jf8k2m4q0000000000000002",
        status: "failed",
        failure: { reason: "npm install failed", exit_code: 1 },
        deploy: false,
        deployment_id: null,
      }),
    ]),
  });
  api.set(`GET ${base}/builds/${buildId}`, { status: 200, body: build() });
  api.set(`GET ${base}/builds/${buildId}/logs`, {
    status: 200,
    body: {
      lines: [
        { seq: 1, stream: "stdout", text: "built", at: "2026-12-02T10:00:02Z" },
      ],
      next_after: 1,
      done: true,
      truncated: false,
    },
  });
  api.set(`GET ${base}/deployments`, {
    status: 200,
    body: listPage([deployment()]),
  });
  api.set(`GET ${base}/runs`, {
    status: 200,
    body: listPage([
      run(),
      run({
        id: "run_01jf8k2m4q0000000000000002",
        outcome: "timeout",
        status: null,
        caller_type: "user",
        caller_id: "usr_01jf8k2m4q0000000000000001",
      }),
    ]),
  });
  api.set(`GET ${base}/runs/${runId}`, { status: 200, body: runDetail() });
  api.set("GET /v1/logs", {
    status: 200,
    body: listPage([
      logEntry({
        run_id: runId,
        request_id: "req_01jf8k2m4q0000000000000001",
        fields: { a: 1 },
      }),
    ]),
  });
  api.set(`GET ${base}/triggers`, {
    status: 200,
    body: {
      data: [
        trigger({ dropped_firings: 2 }),
        trigger({
          id: "trg_01jf8k2m4q0000000000000002",
          kind: "cron",
          events: null,
          cron: "0 9 * * *",
          time_zone: "Europe/Berlin",
          enabled: false,
          next_run_at: "2026-12-04T08:00:00Z",
          last_run: {
            id: runId,
            outcome: "ok",
            started_at: "2026-12-03T08:00:00Z",
          },
        }),
      ],
    },
  });
}

const pages = [
  ["the function list", projectPath("/project/functions/")],
  ["deployments", functionPath()],
  ["a build log sheet", functionPath("", "hello", `&build=${buildId}`)],
  ["runs", functionPath("runs/")],
  ["a run sheet", functionPath("runs/", "hello", `&run=${runId}`)],
  ["logs", functionPath("logs/")],
  ["triggers", functionPath("triggers/")],
  ["invoke", functionPath("invoke/")],
  ["the GitHub link", functionPath("github/")],
  ["settings", functionPath("settings/")],
  ["secrets", projectPath("/project/functions/secrets/")],
] as const;

for (const colorScheme of ["light", "dark"] as const) {
  for (const [name, url] of pages) {
    test(`axe finds no WCAG A or AA violations on functions ${name} in ${colorScheme}`, async ({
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

  test(`axe passes the invoke answer, the trigger dialog and New function in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    fill(api);
    api.set(`POST ${base}/test_invoke`, {
      status: 200,
      body: {
        run_id: runId,
        status: 200,
        headers: { "content-type": "text/plain" },
        body: "hi",
        body_encoding: "utf8",
        duration_ms: 3,
        cold_start: true,
      },
    });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(functionPath("invoke/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add header" }).click();
    await page.getByRole("button", { name: "Send" }).click();
    // The empty header row is refused on its field, and that state passes axe too.
    await expect(
      page.getByText("Enter a header name, or remove the row."),
    ).toBeVisible();
    await axe(page);
    await page.getByLabel("Header 1 name").fill("X-Test");
    await page.getByRole("button", { name: "Send" }).click();
    await expect(page.getByText("200 OK")).toBeVisible();
    await axe(page);

    await page.goto(functionPath("triggers/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add trigger" }).click();
    await expect(
      page.getByRole("dialog", { name: "Add trigger" }),
    ).toBeVisible();
    await axe(page);

    await page.goto(projectPath("/project/functions/"));
    await hydrated(page);
    await page.getByRole("button", { name: "New function" }).first().click();
    await expect(
      page.getByRole("dialog", { name: "New function" }),
    ).toBeVisible();
    await axe(page);
  });
}
