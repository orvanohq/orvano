import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import { expect, problem, test, type ApiMock } from "./fixtures";
import { runId } from "./functions";
import { hydrated } from "./helpers";
import {
  answerFunctions,
  answerLogs,
  explanation,
  functionLine,
  logEntry,
  logsPath,
  requestId,
} from "./logs";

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

/** An entry of each kind, with a function name. */
function fill(api: ApiMock) {
  answerFunctions(api);
  answerLogs(
    api,
    [
      logEntry({ level: "error", status: 500, error_code: "internal" }),
      functionLine({ run_id: runId, fields: { order: 7 } }),
      logEntry({
        service: "logs",
        level: "warn",
        message: "Dropped 12 api entries over this project's limit.",
        request_id: null,
        method: null,
        route: null,
        status: null,
        duration_ms: null,
        error_code: null,
      }),
    ],
    [logEntry()],
  );
  api.set(`GET /v1/logs/requests/${requestId}`, {
    status: 200,
    body: explanation(),
  });
}

async function open(page: Page, query: string, colorScheme: "light" | "dark") {
  await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
  await page.goto(logsPath(query));
  await hydrated(page);
  await expect(page.locator("html")).toHaveAttribute("data-theme", colorScheme);
}

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe passes Search in ${colorScheme}`, async ({ page, api }) => {
    fill(api);
    await open(page, "", colorScheme);
    await expect(page.getByRole("list", { name: "Log entries" })).toBeVisible();
    await axe(page);
  });
}

test("axe passes Live, the explain panel, a hint, the custom range and the sheet", async ({
  page,
  api,
}) => {
  fill(api);
  await open(page, "live=1", "light");
  await expect(page.getByRole("list", { name: "Project log" })).toBeVisible();
  await axe(page);

  await open(page, `request_id=${requestId}`, "dark");
  await expect(
    page.getByRole("region", { name: `Request ${requestId}` }),
  ).toContainText("Function not found");
  await axe(page);

  await page
    .getByRole("button", { name: /^Details of the entry/ })
    .first()
    .click();
  await expect(page.getByRole("dialog", { name: "Log entry" })).toBeVisible();
  await axe(page);
  await page.keyboard.press("Escape");

  api.set(
    "GET /v1/logs",
    problem(422, "logs.range_too_wide", "A search reads at most 1 hour.", {
      hint: "Narrow the range.",
    }),
  );
  await open(page, "range=24h", "light");
  await expect(
    page.getByRole("alert").filter({ hasText: "at most 1 hour" }),
  ).toBeVisible();
  await axe(page);

  await page.getByRole("combobox", { name: "Time" }).click();
  await page.getByRole("option", { name: "Custom" }).click();
  await expect(page.getByLabel("From", { exact: true })).toBeVisible();
  await axe(page);
});
