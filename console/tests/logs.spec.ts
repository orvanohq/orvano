import { expect, page as listPage, problem, signedIn, test } from "./fixtures";
import { fnId, functionPath, answerFunction, runId } from "./functions";
import { hydrated } from "./helpers";
import {
  answerFunctions,
  answerLogs,
  explanation,
  functionLine,
  logEntry,
  logQuery,
  logsPath,
  requestId,
} from "./logs";

const explainPath = `/v1/logs/requests/${requestId}`;

test.describe("the page and Search (AC-1, AC-4, AC-5)", () => {
  test("opens on the last hour, newest first, and shows each entry in words", async ({
    page,
    api,
  }) => {
    answerFunctions(api);
    answerLogs(api, [
      logEntry({ message: "the api entry" }),
      functionLine({ run_id: runId }),
    ]);
    await page.goto(logsPath());
    await expect(page).toHaveTitle("Logs · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("Logs");
    const list = page.getByRole("list", { name: "Log entries" });
    await expect(list.getByText("the api entry")).toBeVisible();
    await expect(
      list.getByText("GET /v1/functions/{name} 404 · 12 ms"),
    ).toBeVisible();
    await expect(
      list.getByText("function.not_found", { exact: true }),
    ).toBeVisible();
    await expect(list.getByRole("link", { name: "hello" })).toBeVisible();
    await expect(
      page.getByRole("status").filter({ hasText: "2 entries" }),
    ).toBeVisible();

    const query = logQuery(api, 0);
    expect(query.get("limit")).toBe("100");
    expect(query.has("order")).toBe(false);
    expect(query.has("cursor")).toBe(false);
    const since = Date.parse(query.get("since") ?? "");
    const until = Date.parse(query.get("until") ?? "");
    expect(until - since).toBe(60 * 60_000);
    expect(until % 1_000).toBe(0);
    await expect(page.getByText("No more entries in last hour.")).toBeVisible();
  });

  test("Load more sends the same parameters with the cursor and appends", async ({
    page,
    api,
  }) => {
    answerLogs(
      api,
      [logEntry({ message: "first page" })],
      [logEntry({ message: "second page" })],
    );
    await page.goto(logsPath());
    await expect(page.getByText("first page")).toBeVisible();
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(page.getByText("second page")).toBeVisible();
    await expect(page.getByText("first page")).toBeVisible();
    const first = logQuery(api, 0);
    const second = logQuery(api, 1);
    expect(second.get("cursor")).toBe("cursor-1");
    second.delete("cursor");
    expect(second.toString()).toBe(first.toString());
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    // The last page takes the button away, so focus moves to the note in its place (verify, WCAG 2.4.3).
    await expect(page.getByText("No more entries in last hour.")).toBeFocused();
  });

  test("the view stops at ten pages with a note", async ({ page, api }) => {
    const pages = Array.from({ length: 11 }, (_, i) => [
      logEntry({ message: `page ${i + 1}` }),
    ]);
    answerLogs(api, ...pages);
    await page.goto(logsPath());
    for (let i = 2; i <= 10; i++) {
      await page.getByRole("button", { name: "Load more" }).click();
      await expect(page.getByText(`page ${i}`, { exact: true })).toBeVisible();
    }
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    await expect(page.getByText(/The view keeps 1,000 entries/)).toBeFocused();
  });

  test("Refresh resolves the range again from its first page", async ({
    page,
    api,
  }) => {
    await page.clock.install({ time: new Date("2026-12-14T10:00:00Z") });
    await page.goto(logsPath());
    await expect.poll(() => api.sent("GET /v1/logs").length).toBe(1);
    await page.clock.fastForward(5_000);
    await page.getByRole("button", { name: "Refresh" }).click();
    await expect.poll(() => api.sent("GET /v1/logs").length).toBe(2);
    expect(
      Date.parse(logQuery(api, 1).get("until") ?? "") -
        Date.parse(logQuery(api, 0).get("until") ?? ""),
    ).toBeGreaterThanOrEqual(5_000);
    expect(logQuery(api, 1).has("cursor")).toBe(false);
  });

  test("an empty search names the range", async ({ page }) => {
    await page.goto(logsPath("range=15m"));
    await expect(
      page.getByText(/No entry matches in last 15 minutes/),
    ).toBeVisible();
  });

  test("Details opens every field and gives focus back", async ({
    page,
    api,
  }) => {
    answerFunctions(api);
    answerLogs(api, [
      functionLine({
        run_id: runId,
        fields: { order: 7 },
        message: "with \u001b[31mcolour",
      }),
    ]);
    await page.goto(logsPath());
    const details = page.getByRole("button", { name: /^Details of the entry/ });
    await details.click();
    const sheet = page.getByRole("dialog", { name: "Log entry" });
    await expect(sheet.getByText("stdout")).toBeVisible();
    await expect(sheet.getByText("\\x1b")).toBeVisible();
    await expect(sheet.getByText('"order": 7')).toBeVisible();
    await expect(sheet.getByRole("link", { name: runId })).toHaveAttribute(
      "href",
      new RegExp(`/console/project/functions/runs/\\?.*run=${runId}`),
    );
    await page.keyboard.press("Escape");
    await expect(sheet).toHaveCount(0);
    await expect(details).toBeFocused();
  });

  test("an entry of an unknown function and service shows their own text", async ({
    page,
    api,
  }) => {
    answerLogs(api, [
      functionLine({
        function_id: "fnc_01jf8k2m4q0000000000000077",
        service: "queues" as "api",
        message: "from elsewhere",
      }),
    ]);
    await page.goto(logsPath());
    const list = page.getByRole("list", { name: "Log entries" });
    await expect(
      list.getByText("fnc_01jf8k2m4q0000000000000077"),
    ).toBeVisible();
    await expect(list.getByText("queues", { exact: true })).toBeVisible();
  });

  test("an entry of a Next.js site shows its service in words (spec 0082)", async ({
    page,
    api,
  }) => {
    answerLogs(api, [
      functionLine({
        service: "sites",
        function_id: null,
        message: "instance started",
      }),
    ]);
    await page.goto(logsPath());
    const list = page.getByRole("list", { name: "Log entries" });
    await expect(list.getByText("instance started")).toBeVisible();
    await expect(list.getByText("Sites", { exact: true })).toBeVisible();
  });
});

test.describe("filters and the address (AC-2, AC-3)", () => {
  test("every filter in the address is sent under the API's name", async ({
    page,
    api,
  }) => {
    answerFunctions(api);
    await page.goto(
      logsPath(
        `range=6h&service=functions&level=warn&function=${fnId}&q=boom&order=asc`,
      ),
    );
    await expect.poll(() => api.sent("GET /v1/logs").length).toBeGreaterThan(0);
    const query = logQuery(api, 0);
    expect(query.get("service")).toBe("functions");
    expect(query.get("level")).toBe("warn");
    expect(query.get("function")).toBe(fnId);
    expect(query.get("q")).toBe("boom");
    expect(query.get("order")).toBe("asc");
    expect(
      Date.parse(query.get("until") ?? "") -
        Date.parse(query.get("since") ?? ""),
    ).toBe(6 * 60 * 60_000);
    await expect(page.getByRole("combobox", { name: "Function" })).toHaveText(
      "hello",
    );
  });

  test("a select changes the address and starts a new search", async ({
    page,
    api,
  }) => {
    await page.goto(logsPath());
    await hydrated(page);
    await page.getByRole("combobox", { name: "Service" }).click();
    await page.getByRole("option", { name: "Functions" }).click();
    await expect(page).toHaveURL(/service=functions/);
    await expect.poll(() => logQuery(api).get("service")).toBe("functions");
    await page.getByRole("combobox", { name: "Level" }).click();
    await page.getByRole("option", { name: "Errors only" }).click();
    await expect(page).toHaveURL(/level=error/);
    await expect.poll(() => logQuery(api).get("level")).toBe("error");
  });

  test("the search applies on submit, trimmed, and Clear filters keeps the mode", async ({
    page,
    api,
  }) => {
    await page.goto(logsPath("level=info"));
    await hydrated(page);
    const before = api.sent("GET /v1/logs").length;
    await page.getByLabel("Search messages").fill("  timeout ");
    await page.waitForTimeout(300);
    expect(api.sent("GET /v1/logs").length).toBe(before);
    await page
      .getByRole("search", { name: "Message search" })
      .getByRole("button", { name: "Search", exact: true })
      .click();
    await expect(page).toHaveURL(/q=timeout/);
    await expect.poll(() => logQuery(api).get("q")).toBe("timeout");
    // Applying never remounts the form, so focus stays on its button (verify, WCAG 2.4.3).
    await expect(
      page
        .getByRole("search", { name: "Message search" })
        .getByRole("button", { name: "Search", exact: true }),
    ).toBeFocused();
    await page.getByRole("button", { name: "Clear filters" }).click();
    await expect(page).not.toHaveURL(/q=|level=/);
    // Clear filters leaves with the filters: focus moves to the first filter, and the field empties.
    await expect(page.getByRole("combobox", { name: "Time" })).toBeFocused();
    await expect(page.getByLabel("Search messages")).toHaveValue("");
    await expect(
      page.getByRole("button", { name: "Search", pressed: true }),
    ).toBeVisible();
  });

  test("unreadable values are dropped with one notice", async ({
    page,
    api,
  }) => {
    await page.goto(
      logsPath("service=nope&level=loud&function=hello&range=2d&order=up"),
    );
    const notice = page.getByRole("status").filter({ hasText: "left out" });
    await expect(notice).toContainText('the service "nope"');
    await expect(notice).toContainText('the level "loud"');
    await expect(notice).toContainText("function ID");
    await expect(notice).toContainText('the time range "2d"');
    await expect.poll(() => api.sent("GET /v1/logs").length).toBeGreaterThan(0);
    const query = logQuery(api, 0);
    expect(query.has("service")).toBe(false);
    expect(query.has("level")).toBe(false);
    expect(query.has("function")).toBe(false);
  });

  test("a custom range applies with its button and is sent as UTC", async ({
    page,
    api,
  }) => {
    await page.goto(logsPath());
    await hydrated(page);
    await page.getByRole("combobox", { name: "Time" }).click();
    await page.getByRole("option", { name: "Custom" }).click();
    await expect(page.getByText(/^Times are in /)).toBeVisible();
    await page.getByLabel("From", { exact: true }).fill("2026-12-14T09:00");
    await page.getByLabel("To", { exact: true }).fill("2026-12-14T08:00");
    await page.getByRole("button", { name: "Apply range" }).click();
    await expect(
      page.getByText("The start must be before the end."),
    ).toBeVisible();
    await page.getByLabel("To", { exact: true }).fill("2026-12-14T09:30");
    await page.getByRole("button", { name: "Apply range" }).click();
    await expect(page).toHaveURL(/range=custom/);
    await expect(
      page.getByRole("button", { name: "Apply range" }),
    ).toBeFocused();
    await expect(page.getByLabel("To", { exact: true })).toHaveValue(
      "2026-12-14T09:30",
    );
    await expect
      .poll(() => {
        const query = logQuery(api);
        return (
          Date.parse(query.get("until") ?? "") -
          Date.parse(query.get("since") ?? "")
        );
      })
      .toBe(30 * 60_000);
    expect(logQuery(api).get("since")).toMatch(/Z$/);
  });

  test("a custom range with its start after its end runs no search", async ({
    page,
    api,
  }) => {
    await page.goto(
      logsPath(
        "range=custom&since=2026-12-14T10:00:00Z&until=2026-12-14T09:00:00Z",
      ),
    );
    await expect(
      page.getByText("The start must be before the end."),
    ).toBeVisible();
    await page.waitForTimeout(300);
    expect(api.sent("GET /v1/logs")).toHaveLength(0);
  });
});

test.describe("a request (AC-5, AC-7)", () => {
  test("a request ID searches every kept day and explains the request", async ({
    page,
    api,
  }) => {
    api.set(`GET ${explainPath}`, { status: 200, body: explanation() });
    answerLogs(api, [logEntry()]);
    await page.goto(logsPath(`request_id=${requestId}`));
    const panel = page.getByRole("region", { name: `Request ${requestId}` });
    await expect(
      panel.getByText(/answered 404 function.not_found/),
    ).toBeVisible();
    await expect(
      panel.getByText(/^Function not found \(function\.not_found\)$/),
    ).toBeVisible();
    await expect(
      panel.getByText("Check the name with function.list."),
    ).toBeVisible();
    await expect(
      panel.getByRole("link", { name: "Read about this error" }),
    ).toHaveAttribute(
      "href",
      "https://orvano.dev/docs/api/errors/#function.not_found",
    );
    const query = logQuery(api, 0);
    expect(query.get("request_id")).toBe(requestId);
    expect(query.has("since")).toBe(false);
    expect(query.has("until")).toBe(false);
    await expect(page.getByRole("combobox", { name: "Time" })).toBeDisabled();
    await expect(page.getByRole("button", { name: "Live" })).toBeDisabled();
  });

  test("Show this request sets the filter from an entry", async ({
    page,
    api,
  }) => {
    api.set(`GET ${explainPath}`, { status: 200, body: explanation() });
    answerLogs(api, [logEntry({ message: "the failing call" })]);
    await page.goto(logsPath());
    await page
      .getByRole("button", { name: `Show this request ${requestId}` })
      .click();
    await expect(page).toHaveURL(new RegExp(`request_id=${requestId}`));
    // Its row is replaced, so focus moves to the request's panel, never to the page body (verify, WCAG 2.4.3).
    await expect(
      page.getByRole("region", { name: `Request ${requestId}` }),
    ).toBeFocused();
    expect(api.sent(`GET ${explainPath}`)).toHaveLength(1);
  });

  test("a typed request ID is checked before any call", async ({
    page,
    api,
  }) => {
    await page.goto(logsPath());
    await hydrated(page);
    await page.getByLabel("Request ID").fill("req_nope");
    await page.getByRole("button", { name: "Show request" }).click();
    await expect(page.getByText(/Use a request ID/)).toBeVisible();
    expect(api.sent(`GET ${explainPath}`)).toHaveLength(0);
    await page.getByLabel("Request ID").fill(requestId);
    await page.getByLabel("Request ID").press("Enter");
    await expect(page).toHaveURL(new RegExp(`request_id=${requestId}`));
    await expect(page.getByLabel("Request ID")).toBeFocused();
    // Clear request leaves with the value, so focus goes back to the field.
    await page.getByRole("button", { name: "Clear request" }).click();
    await expect(page).not.toHaveURL(/request_id=/);
    await expect(page.getByLabel("Request ID")).toBeFocused();
    await expect(page.getByLabel("Request ID")).toHaveValue("");
  });

  test("a request not found yet says so and offers Try again", async ({
    page,
    api,
  }) => {
    api.set(
      `GET ${explainPath}`,
      problem(404, "logs.request_not_found", "No entry for this request.", {
        hint: "Wait a few seconds and try again.",
      }),
      { status: 200, body: explanation({ error: null }) },
    );
    await page.goto(logsPath(`request_id=${requestId}`));
    const panel = page.getByRole("region", { name: `Request ${requestId}` });
    await expect(
      panel.getByText("No entry for this request in the kept days yet"),
    ).toBeVisible();
    await expect(
      panel.getByText("Wait a few seconds and try again."),
    ).toBeVisible();
    await panel.getByRole("button", { name: "Try again" }).click();
    await expect(
      panel.getByText("function.not_found: No catalog entry for this code."),
    ).toBeVisible();
  });

  test("only function output logged says so", async ({ page, api }) => {
    api.set(`GET ${explainPath}`, {
      status: 200,
      body: explanation({
        request: null,
        error: null,
        summary: "Only function lines.",
      }),
    });
    await page.goto(logsPath(`request_id=${requestId}`));
    await expect(
      page.getByText("Only function output was logged for this request."),
    ).toBeVisible();
  });

  test("a docs address that is not a web address stays text", async ({
    page,
    api,
  }) => {
    const base = explanation();
    api.set(`GET ${explainPath}`, {
      status: 200,
      body: explanation({
        error: { ...base.error!, docs_url: "javascript:alert(1)" },
      }),
    });
    await page.goto(logsPath(`request_id=${requestId}`));
    await expect(page.getByText("javascript:alert(1)")).toBeVisible();
    await expect(
      page.getByRole("link", { name: "Read about this error" }),
    ).toHaveCount(0);
  });
});

test.describe("problems as hints (AC-8)", () => {
  test("a range too wide is shown and tied to the Time filter", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/logs",
      problem(422, "logs.range_too_wide", "A search reads at most 1 hour.", {
        hint: "Narrow the range, or search by a request ID.",
      }),
    );
    await page.goto(logsPath("range=24h"));
    const alert = page.getByRole("alert").filter({ hasText: "at most 1 hour" });
    await expect(alert).toContainText("Narrow the range");
    const id = await alert.getAttribute("id");
    expect(id).toBeTruthy();
    await expect(page.getByRole("combobox", { name: "Time" })).toHaveAttribute(
      "aria-describedby",
      new RegExp(id ?? "none"),
    );
  });

  test("a too broad search shows its hint and Try again reads again", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/logs",
      problem(422, "logs.search_too_broad", "The search took too long.", {
        hint: "Narrow the range or add a filter.",
      }),
      { status: 200, body: listPage([logEntry({ message: "now it works" })]) },
    );
    await page.goto(logsPath("q=a"));
    await expect(
      page.getByRole("alert").filter({ hasText: "took too long" }),
    ).toContainText("Narrow the range or add a filter.");
    await page.getByRole("button", { name: "Try again" }).click();
    await expect(page.getByText("now it works")).toBeVisible();
  });

  test("a 429 waits for Retry-After before Try again", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/logs",
      problem(
        429,
        "rate_limit.exceeded",
        "You may search this project's logs 60 times a minute.",
        {},
        { "Retry-After": "2" },
      ),
    );
    await page.goto(logsPath());
    const alert = page.getByRole("alert").filter({ hasText: "Too many" });
    await expect(alert).toContainText("Wait 2 seconds, then try again.");
    const retry = alert.getByRole("button", { name: "Try again" });
    await expect(retry).toBeDisabled();
    await expect(retry).toBeEnabled({ timeout: 4_000 });
    expect(api.sent("GET /v1/logs")).toHaveLength(1);
  });

  test("logs.busy is retried once by itself, then shown", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/logs",
      problem(503, "logs.busy", "Too many log searches run right now.", {
        hint: "Try again in a second.",
      }),
    );
    await page.goto(logsPath());
    await expect(
      page.getByRole("alert").filter({ hasText: "run right now" }),
    ).toBeVisible({ timeout: 5_000 });
    expect(api.sent("GET /v1/logs")).toHaveLength(2);
  });

  // covers: AC-8 (a later page)
  test("a failed later page keeps the entries and Try again reads that page again", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/logs",
      {
        status: 200,
        body: listPage([logEntry({ message: "first page" })], "cursor-1"),
      },
      problem(422, "logs.search_too_broad", "The search took too long.", {
        hint: "Narrow the range or add a filter.",
      }),
      { status: 200, body: listPage([logEntry({ message: "second page" })]) },
    );
    await page.goto(logsPath());
    await expect(page.getByText("first page")).toBeVisible();
    await page.getByRole("button", { name: "Load more" }).click();
    const alert = page
      .getByRole("alert")
      .filter({ hasText: "The search took too long." });
    await expect(alert).toBeVisible();
    await expect(page.getByText("first page")).toBeVisible();
    await alert.getByRole("button", { name: "Try again" }).click();
    await expect(page.getByText("second page")).toBeVisible();
    await expect(page.getByText("first page")).toBeVisible();
    const retried = logQuery(api, 2);
    expect(retried.get("cursor")).toBe("cursor-1");
    retried.delete("cursor");
    expect(retried.toString()).toBe(logQuery(api, 0).toString());
  });

  test("a cursor the server refuses starts the search again once", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/logs",
      { status: 200, body: listPage([logEntry({ message: "one" })], "c1") },
      problem(400, "pagination.cursor_invalid", "The cursor is not valid."),
      { status: 200, body: listPage([logEntry({ message: "again" })]) },
    );
    await page.goto(logsPath());
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(page.getByText("again")).toBeVisible();
    expect(logQuery(api, 2).has("cursor")).toBe(false);
  });

  test("a refused filter shows its message beside the filter", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/logs",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "query",
            field: "q",
            code: "invalid",
            detail: "q must not hold a NUL.",
          },
        ],
      }),
    );
    await page.goto(logsPath("q=x"));
    await expect(page.getByText("q must not hold a NUL.")).toBeVisible();
    await expect(page.getByLabel("Search messages")).toHaveAttribute(
      "aria-invalid",
      "true",
    );
  });

  test("an unreachable server says so", async ({ page, api }) => {
    api.set("GET /v1/logs", "network");
    await page.goto(logsPath());
    await expect(
      page.getByRole("alert").filter({ hasText: "Could not reach Orvano" }),
    ).toBeVisible();
  });
});

test.describe("Live (AC-6, AC-9, AC-10)", () => {
  test("follows without a range, order or request, and back to Search", async ({
    page,
    api,
  }) => {
    answerLogs(api, [logEntry({ message: "live entry", level: "info" })]);
    await page.goto(logsPath("live=1&level=info&order=asc"));
    const log = page.getByRole("list", { name: "Project log" });
    await expect(log.getByText("live entry")).toBeVisible();
    const query = logQuery(api, 0);
    expect(query.get("level")).toBe("info");
    expect(query.get("order")).toBe("desc");
    expect(query.get("limit")).toBe("200");
    expect(query.has("since")).toBe(false);
    expect(query.has("until")).toBe(false);
    await expect(page.getByRole("combobox", { name: "Time" })).toHaveCount(0);
    await expect
      .poll(() => api.sent("GET /v1/logs").length, { timeout: 10_000 })
      .toBeGreaterThan(1);
    await expect(log.getByText("live entry")).toHaveCount(1);

    await page
      .getByRole("group", { name: "Mode" })
      .getByRole("button", { name: "Search" })
      .click();
    await expect(page).not.toHaveURL(/live=1/);
    await expect(page).toHaveURL(/order=asc/);
    await expect(page.getByRole("list", { name: "Log entries" })).toBeVisible();
    expect(logQuery(api).get("order")).toBe("asc");
  });

  test("Pause stops the reads and Resume reads at once", async ({
    page,
    api,
  }) => {
    await page.goto(logsPath("live=1"));
    await expect.poll(() => api.sent("GET /v1/logs").length).toBeGreaterThan(0);
    await page.getByRole("button", { name: "Pause" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Paused" }),
    ).toBeVisible();
    const paused = api.sent("GET /v1/logs").length;
    await page.waitForTimeout(4_000);
    expect(api.sent("GET /v1/logs").length).toBe(paused);
    await page.getByRole("button", { name: "Resume" }).click();
    await expect
      .poll(() => api.sent("GET /v1/logs").length, { timeout: 2_000 })
      .toBeGreaterThan(paused);
  });

  test("Show this request in Live switches to Search", async ({
    page,
    api,
  }) => {
    api.set(`GET ${explainPath}`, { status: 200, body: explanation() });
    answerLogs(api, [logEntry({ message: "live entry" })]);
    await page.goto(logsPath("live=1"));
    await page
      .getByRole("button", { name: `Show this request ${requestId}` })
      .click();
    await expect(page).not.toHaveURL(/live=1/);
    await expect(
      page.getByRole("region", { name: `Request ${requestId}` }),
    ).toBeVisible();
  });

  test("live with a request ID is read as Search with a notice", async ({
    page,
  }) => {
    await page.goto(logsPath(`live=1&request_id=${requestId}`));
    await expect(
      page.getByRole("status").filter({ hasText: "Live does not follow" }),
    ).toBeVisible();
    await expect(page.getByRole("list", { name: "Project log" })).toHaveCount(
      0,
    );
  });

  test("a rerender with the same filters does not restart the follower", async ({
    page,
    api,
  }) => {
    answerLogs(api, [logEntry({ message: "live entry" })]);
    await page.goto(logsPath("live=1"));
    await expect(page.getByText("live entry")).toBeVisible();
    const start = api.sent("GET /v1/logs").length;
    // Opening and closing the sheet rerenders the page with a new filter object each time; a restart would read again.
    for (let i = 0; i < 3; i++) {
      await page.getByRole("button", { name: /^Details of the entry/ }).click();
      await page.keyboard.press("Escape");
      await expect(page.getByRole("dialog")).toHaveCount(0);
    }
    await page.waitForTimeout(1_000);
    expect(api.sent("GET /v1/logs").length - start).toBeLessThanOrEqual(1);
  });

  test("the function Logs tab opens the page live with its filters", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    await page.goto(functionPath("logs/", "hello", "&level=warn&q=boom"));
    const link = page.getByRole("link", { name: "Open in Logs" });
    await expect(link).toHaveAttribute(
      "href",
      new RegExp(
        `/console/project/logs/\\?project=prj_\\w+&level=warn&function=${fnId}&q=boom&live=1$`,
      ),
    );
    await link.click();
    await expect(page.getByRole("list", { name: "Project log" })).toBeVisible();
    await expect.poll(() => logQuery(api).get("function")).toBe(fnId);
  });
});

test("a viewer reads the whole page (AC-11)", async ({ page, api }) => {
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role: "viewer" },
  });
  answerLogs(api, [logEntry({ message: "visible to viewers" })]);
  await page.goto(logsPath());
  await expect(page.getByText("visible to viewers")).toBeVisible();
  await expect(page.getByRole("button", { name: "Live" })).toBeEnabled();
});

// covers: AC-11
test("tenant text stays text and nothing but the filters is kept", async ({
  page,
  api,
}) => {
  const markup = '<img src="x" alt="tenant markup">';
  api.set(`GET ${explainPath}`, {
    status: 200,
    body: explanation({ summary: markup }),
  });
  answerLogs(api, [logEntry({ message: markup })]);
  await page.goto(logsPath());
  const list = page.getByRole("list", { name: "Log entries" });
  await expect(list.getByText(markup)).toBeVisible();
  await expect(page.getByRole("img", { name: "tenant markup" })).toHaveCount(0);
  await list
    .getByRole("button", { name: `Show this request ${requestId}` })
    .click();
  await expect(
    page
      .getByRole("region", { name: `Request ${requestId}` })
      .getByText(markup),
  ).toBeVisible();
  await expect(page.getByRole("img", { name: "tenant markup" })).toHaveCount(0);
  const kept = await page.evaluate(() => [
    ...Object.keys(localStorage),
    ...Object.keys(sessionStorage),
  ]);
  expect(kept).toEqual([]);
  const keys = [...new URL(page.url()).searchParams.keys()].sort();
  expect(keys).toEqual(["project", "request_id"]);
});
