import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import {
  answerFunction,
  answerGitHubApp,
  build,
  buildId,
  deployment,
  deploymentId,
  fnInfo,
  functionPath,
  githubLink,
  logEntry,
  run,
  runDetail,
  runId,
  trigger,
  triggerId,
} from "./functions";
import { hydrated, projectPath } from "./helpers";

const base = "/v1/functions/hello";

test.describe("the function list (AC-1, AC-2)", () => {
  test("an empty project explains functions and offers New function", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/functions/"));
    await expect(
      page.getByRole("heading", { level: 1, name: "Functions" }),
    ).toBeVisible();
    await expect(
      page.getByRole("heading", { name: "No functions yet" }),
    ).toBeVisible();
  });

  test("a function shows its runtime, state and callers in words", async ({
    page,
    api,
  }) => {
    answerFunction(api, fnInfo({ invoke: ["guests", "label:beta"] }));
    await page.goto(projectPath("/project/functions/"));
    const row = page.getByRole("row", { name: /hello/ });
    await expect(row).toContainText("Node.js 22");
    await expect(row).toContainText("Live");
    await expect(row).toContainText("Guests, 1 label");
  });

  test("New function creates it and opens it", async ({ page, api }) => {
    api.set(`POST /v1/functions`, { status: 201, body: fnInfo() });
    answerFunction(
      api,
      fnInfo({ active_deployment: null, latest_build: null }),
    );
    api.set("GET /v1/functions", { status: 200, body: listPage([]) });
    await page.goto(projectPath("/project/functions/"));
    await hydrated(page);
    await page.getByRole("button", { name: "New function" }).first().click();
    const dialog = page.getByRole("dialog", { name: "New function" });
    await dialog.getByLabel("Name").fill("hello");
    await dialog.getByRole("button", { name: /create/i }).click();
    await expect(page).toHaveURL(/function=hello/);
    const sent = api.sent("POST /v1/functions")[0];
    expect(sent.body).toEqual({ name: "hello", runtime: "node22" });
    expect(sent.headers["orvano-project"]).toBe(sampleProject.id);
  });
});

test.describe("one function (AC-3 to AC-7)", () => {
  test("the header has the address and the tabs mark the current page", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    await page.goto(functionPath());
    await expect(
      page.getByRole("heading", { level: 1, name: "hello" }),
    ).toBeVisible();
    // On the server's API address, which may not be the console's (spec 0105, AC-13).
    await expect(
      page.getByText(`https://orvano.example.com/fn/${sampleProject.id}/hello`),
    ).toBeVisible();
    await expect(
      page.getByRole("button", { name: "Copy the function's address" }),
    ).toBeVisible();
    const tabs = page.getByRole("navigation", { name: "Function pages" });
    await expect(
      tabs.getByRole("link", { name: "Deployments" }),
    ).toHaveAttribute("aria-current", "page");
  });

  test("an address that is not known yet is never the console's own, and cannot be copied (spec 0105, AC-13)", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(
      "GET /v1/mcp_setup",
      problem(503, "database.unavailable", "Try again."),
    );
    await page.goto(functionPath());
    await expect(page.getByText(`/fn/${sampleProject.id}/hello`)).toBeVisible();
    await expect(
      page.getByRole("button", { name: "Copy the function's address" }),
    ).toHaveCount(0);
    await expect(page.getByText("localhost:3100")).toHaveCount(0);
  });

  test("an unknown function says so", async ({ page, api }) => {
    api.set(
      "GET /v1/functions/nope",
      problem(404, "function.not_found", "No function nope."),
    );
    await page.goto(functionPath("", "nope"));
    await expect(page.getByText("Function not found")).toBeVisible();
  });

  test("Deploy uploads the archive with deploy=true and opens its log", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`POST ${base}/builds`, {
      status: 202,
      body: build({ status: "queued", finished_at: null, duration_ms: null }),
    });
    api.set(`GET ${base}/builds/${buildId}`, {
      status: 200,
      body: build({ status: "queued" }),
    });
    api.set(`GET ${base}/builds/${buildId}/logs`, {
      status: 200,
      body: {
        lines: [
          {
            seq: 1,
            stream: "stdout",
            text: "npm \u001b[32mok\u001b[0m",
            at: "2026-12-02T10:00:02Z",
          },
        ],
        next_after: 1,
        done: true,
        truncated: false,
      },
    });
    await page.goto(functionPath());
    await hydrated(page);
    await page.getByRole("button", { name: "Deploy", exact: true }).click();
    const dialog = page.getByRole("dialog", { name: "Deploy hello" });
    await dialog.getByLabel("Archive").setInputFiles({
      name: "hello.zip",
      mimeType: "application/zip",
      buffer: Buffer.from("PK\u0003\u0004"),
    });
    await dialog.getByRole("button", { name: "Deploy" }).click();
    await expect(page).toHaveURL(new RegExp(`build=${buildId}`));
    const sent = api.sent(`POST ${base}/builds`)[0];
    expect(sent.search).toBe("?deploy=true");
    expect(sent.headers["content-type"]).toMatch(/multipart\/form-data/);
    const sheet = page.getByRole("dialog", { name: buildId });
    await expect(sheet.getByText("npm \\x1b[32mok\\x1b[0m")).toBeVisible();
  });

  test("a failed build says why in words, and a finished log reads the deployments again", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`GET ${base}/builds/${buildId}`, {
      status: 200,
      body: build({
        status: "failed",
        failure: { reason: "exit_code", exit_code: 3 },
        deployment_id: null,
      }),
    });
    api.set(`GET ${base}/builds/${buildId}/logs`, {
      status: 200,
      body: { lines: [], next_after: 0, done: true, truncated: false },
    });
    await page.goto(functionPath("", "hello", `&build=${buildId}`));
    const sheet = page.getByRole("dialog", { name: buildId });
    await expect(
      sheet.getByText("A build step failed, exit code 3"),
    ).toBeVisible();
    await expect(sheet.locator("code", { hasText: "exit_code" })).toBeVisible();
    // A deploying build changes the active deployment only when it ends (spec 0068 verify).
    await expect
      .poll(() => api.sent(`GET ${base}/deployments`).length)
      .toBeGreaterThan(1);
  });

  test("Make active calls activate on that deployment", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    const older = "dpl_01jf8k2m4q0000000000000002";
    api.set(`GET ${base}/deployments`, {
      status: 200,
      body: listPage([deployment(), deployment({ id: older, active: false })]),
    });
    api.set(`POST ${base}/deployments/${older}/activate`, {
      status: 200,
      body: deployment({ id: older }),
    });
    await page.goto(functionPath());
    await page
      .getByRole("button", { name: `Make deployment ${older} active` })
      .click();
    await expect(
      page.getByRole("status").getByText(`${older} is now active`),
    ).toBeVisible();
    expect(api.sent(`POST ${base}/deployments/${older}/activate`)).toHaveLength(
      1,
    );
    expect(deploymentId).not.toBe(older);
  });

  test("Delete deployment asks first, then says it was deleted", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    const older = "dpl_01jf8k2m4q0000000000000002";
    const row = deployment({ id: older, active: false });
    api.set(
      `GET ${base}/deployments`,
      { status: 200, body: listPage([deployment(), row]) },
      { status: 200, body: listPage([deployment()]) },
    );
    api.set(`DELETE ${base}/deployments/${older}`, { status: 204, body: null });
    await page.goto(functionPath());
    await page
      .getByRole("button", { name: `Delete deployment ${older}` })
      .click();
    const dialog = page.getByRole("dialog", {
      name: "Delete this deployment?",
    });
    await expect(dialog).toContainText("cannot be undone");
    expect(api.sent(`DELETE ${base}/deployments/${older}`)).toHaveLength(0);
    await dialog.getByRole("button", { name: "Delete deployment" }).click();
    await expect(
      page.getByRole("status").getByText(`Deployment ${older} was deleted.`),
    ).toBeVisible();
    expect(api.sent(`DELETE ${base}/deployments/${older}`)).toHaveLength(1);
    await expect(
      page.getByRole("button", { name: `Delete deployment ${older}` }),
    ).toHaveCount(0);
  });

  test("AC-5: a running build has Cancel, a finished one without a deployment has Deploy and Delete", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    const running = "bld_01jf8k2m4q0000000000000002";
    const spare = "bld_01jf8k2m4q0000000000000003";
    api.set(`GET ${base}/builds`, {
      status: 200,
      body: listPage([
        build({
          id: running,
          status: "building",
          finished_at: null,
          duration_ms: null,
          deployment_id: null,
        }),
        build({ id: spare, deploy: false, deployment_id: null }),
        build(),
      ]),
    });
    api.set(`POST ${base}/builds/${running}/cancel`, {
      status: 200,
      body: build({ id: running, status: "canceled", deployment_id: null }),
    });
    api.set(`POST ${base}/deployments`, {
      status: 201,
      body: deployment({ id: "dpl_01jf8k2m4q0000000000000009" }),
    });
    api.set(`DELETE ${base}/builds/${spare}`, { status: 204, body: null });
    await page.goto(functionPath());
    await hydrated(page);

    // Only the build that still runs can be canceled; the deployed one has neither Deploy nor Delete.
    await expect(
      page.getByRole("button", { name: `Cancel build ${spare}` }),
    ).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: `Deploy build ${buildId}` }),
    ).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: `Delete build ${buildId}` }),
    ).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: `Delete build ${running}` }),
    ).toHaveCount(0);

    await page.getByRole("button", { name: `Cancel build ${running}` }).click();
    await expect(
      page.getByRole("status").getByText(`Build ${running} was canceled.`),
    ).toBeVisible();
    expect(api.sent(`POST ${base}/builds/${running}/cancel`)).toHaveLength(1);

    await page.getByRole("button", { name: `Deploy build ${spare}` }).click();
    const confirmDeploy = page.getByRole("dialog", {
      name: "Deploy this build?",
    });
    await confirmDeploy.getByRole("button", { name: "Deploy build" }).click();
    await expect(
      page.getByRole("status").getByText(`Build ${spare} is now live.`),
    ).toBeVisible();
    expect(api.sent(`POST ${base}/deployments`)[0].body).toEqual({
      build: spare,
      activate: true,
    });

    await page.getByRole("button", { name: `Delete build ${spare}` }).click();
    await page
      .getByRole("dialog", { name: "Delete this build?" })
      .getByRole("button", { name: "Delete build" })
      .click();
    await expect(
      page.getByRole("status").getByText(`Build ${spare} was deleted.`),
    ).toBeVisible();
    expect(api.sent(`DELETE ${base}/builds/${spare}`)).toHaveLength(1);
  });

  test("AC-19: a 409 shows its detail and hint and reads the lists again", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    const older = "dpl_01jf8k2m4q0000000000000002";
    api.set(`GET ${base}/deployments`, {
      status: 200,
      body: listPage([deployment(), deployment({ id: older, active: false })]),
    });
    api.set(
      `POST ${base}/deployments/${older}/activate`,
      problem(
        409,
        "function_deployment.gone",
        "The deployment changed meanwhile.",
        { hint: "Look at the list again." },
      ),
    );
    await page.goto(functionPath());
    await hydrated(page);
    const reads = api.sent(`GET ${base}/deployments`).length;
    await page
      .getByRole("button", { name: `Make deployment ${older} active` })
      .click();
    const alert = page
      .getByRole("alert")
      .filter({ hasText: "The deployment changed meanwhile." });
    await expect(alert).toContainText("Look at the list again.");
    await expect
      .poll(() => api.sent(`GET ${base}/deployments`).length)
      .toBeGreaterThan(reads);
  });
});

test.describe("settings and secrets (AC-11, AC-15)", () => {
  test("Save limits sends only the changed field, in milliseconds", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`PATCH ${base}`, {
      status: 200,
      body: fnInfo({ timeout_ms: 20_000 }),
    });
    await page.goto(functionPath("settings/"));
    const timeout = page.getByLabel("Timeout in seconds");
    await timeout.fill("20");
    await page.getByRole("button", { name: "Save limits" }).click();
    await expect.poll(() => api.sent(`PATCH ${base}`).length).toBe(1);
    expect(api.sent(`PATCH ${base}`)[0].body).toEqual({ timeout_ms: 20_000 });
    // The form is not remounted by the save, so its status line stays (spec 0068 verify).
    await expect(
      page.getByRole("status").filter({ hasText: "Limits saved" }),
    ).toHaveText("Limits saved. The next call uses them.");
    await expect(timeout).toHaveValue("20");
  });

  test("Save runtime sends the picked runtime and says when it is used", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`PATCH ${base}`, {
      status: 200,
      body: fnInfo({ runtime: "python313" }),
    });
    await page.goto(functionPath("settings/"));
    await hydrated(page);
    const save = page.getByRole("button", { name: "Save runtime" });
    await expect(save).toBeDisabled();
    await page.getByRole("combobox", { name: "Runtime" }).click();
    await page
      .getByRole("option")
      .filter({ hasNotText: "Node.js 22" })
      .first()
      .click();
    await save.click();
    await expect(
      page.getByRole("status").filter({ hasText: "Runtime saved" }),
    ).toHaveText("Runtime saved. The next build uses it.");
    const body = api.sent(`PATCH ${base}`)[0].body as Record<string, string>;
    expect(Object.keys(body)).toEqual(["runtime"]);
    expect(body.runtime).not.toBe("node22");
  });

  test("Save who may call sends the whole list and says it in words", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`PATCH ${base}`, {
      status: 200,
      body: fnInfo({ invoke: ["users"] }),
    });
    await page.goto(functionPath("settings/"));
    await hydrated(page);
    const save = page.getByRole("button", { name: "Save who may call" });
    await expect(save).toBeDisabled();
    await page.getByRole("checkbox", { name: "Signed in users" }).check();
    await save.click();
    await expect(
      page.getByRole("status").filter({ hasText: "Who may call:" }),
    ).toHaveText("Saved. Who may call: Signed in users.");
    expect(api.sent(`PATCH ${base}`)[0].body).toEqual({ invoke: ["users"] });
  });

  test("Delete function asks for the typed name, then lands on the list with focus on its heading", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`DELETE ${base}`, { status: 204, body: null });
    await page.goto(functionPath("settings/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Delete function" }).click();
    const dialog = page.getByRole("dialog", { name: "Delete hello?" });
    const confirm = dialog.getByRole("button", { name: "Delete" });
    await expect(confirm).toBeDisabled();
    await dialog.getByRole("textbox").fill("hello");
    await confirm.click();
    await expect.poll(() => api.sent(`DELETE ${base}`).length).toBe(1);
    await expect(page).toHaveURL(/deleted=hello/);
    await expect(
      page.getByText("The function hello was deleted."),
    ).toBeVisible();
    await expect(
      page.getByRole("heading", { level: 1, name: "Functions" }),
    ).toBeFocused();
  });

  test("a viewer reads settings without save or delete", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    answerFunction(api);
    await page.goto(functionPath("settings/"));
    await expect(page.getByLabel("Timeout in seconds")).toBeVisible();
    await expect(page.getByRole("button", { name: "Save limits" })).toHaveCount(
      0,
    );
    await expect(
      page.getByRole("button", { name: "Delete function" }),
    ).toHaveCount(0);
  });

  test("Add secret sends the name and value and never shows the value", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/secrets", {
      status: 200,
      body: {
        name: "STRIPE_KEY",
        created_at: "2026-12-03T10:00:00Z",
        updated_at: "2026-12-03T10:00:00Z",
      },
    });
    await page.goto(projectPath("/project/functions/secrets/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add secret" }).click();
    const dialog = page.getByRole("dialog");
    await dialog.getByLabel("Name").fill("STRIPE_KEY");
    await dialog.getByLabel("Value").fill("sk_test_123");
    await dialog
      .getByRole("button", { name: /save|add/i })
      .last()
      .click();
    await expect.poll(() => api.sent("POST /v1/secrets").length).toBe(1);
    expect(api.sent("POST /v1/secrets")[0].body).toEqual({
      name: "STRIPE_KEY",
      value: "sk_test_123",
    });
    await expect(page.getByText("sk_test_123")).toHaveCount(0);
  });

  test("Change value replaces a secret and Delete removes it, each after its own dialog", async ({
    page,
    api,
  }) => {
    const secret = {
      name: "STRIPE_KEY",
      created_at: "2026-12-03T10:00:00Z",
      updated_at: "2026-12-03T10:00:00Z",
    };
    api.set("GET /v1/secrets", { status: 200, body: listPage([secret]) });
    api.set("POST /v1/secrets", { status: 200, body: secret });
    api.set("DELETE /v1/secrets/STRIPE_KEY", { status: 204, body: null });
    await page.goto(projectPath("/project/functions/secrets/"));
    await hydrated(page);
    await page
      .getByRole("button", { name: "Change value of STRIPE_KEY" })
      .click();
    const change = page.getByRole("dialog", {
      name: "Change the value of STRIPE_KEY",
    });
    await expect(change.getByLabel("Name")).toHaveAttribute("readonly", "");
    await expect(change.getByLabel("Value")).toHaveValue("");
    await change.getByLabel("Value").fill("sk_test_456");
    await change.getByRole("button", { name: "Replace value" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "was replaced" }),
    ).toContainText("The value of STRIPE_KEY was replaced.");
    expect(api.sent("POST /v1/secrets")[0].body).toEqual({
      name: "STRIPE_KEY",
      value: "sk_test_456",
    });
    await expect(page.getByText("sk_test_456")).toHaveCount(0);

    await page.getByRole("button", { name: "Delete STRIPE_KEY" }).click();
    api.set("GET /v1/secrets", { status: 200, body: listPage([]) });
    await page
      .getByRole("dialog", { name: "Delete STRIPE_KEY?" })
      .getByRole("button", { name: "Delete secret" })
      .click();
    await expect(
      page.getByRole("status").filter({ hasText: "was deleted" }),
    ).toHaveText("The secret STRIPE_KEY was deleted.");
    expect(api.sent("DELETE /v1/secrets/STRIPE_KEY")).toHaveLength(1);
    await expect(
      page.getByRole("heading", { name: "No secrets yet" }),
    ).toBeVisible();
  });

  test("a reserved secret name is refused before sending", async ({
    page,
    api,
  }) => {
    await page.goto(projectPath("/project/functions/secrets/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add secret" }).click();
    const dialog = page.getByRole("dialog");
    await dialog.getByLabel("Name").fill("ORVANO_TOKEN");
    await dialog.getByLabel("Value").fill("x");
    await dialog
      .getByRole("button", { name: /save|add/i })
      .last()
      .click();
    await expect(dialog.getByText(/keeps this name/)).toBeVisible();
    expect(api.sent("POST /v1/secrets")).toHaveLength(0);
  });
});

test.describe("runs (AC-8, AC-9)", () => {
  test("the outcome filter lives in the address and is sent", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`GET ${base}/runs`, { status: 200, body: listPage([run()]) });
    await page.goto(functionPath("runs/", "hello", "&outcome=timeout"));
    await expect(page.getByRole("table", { name: /Runs/ })).toBeVisible();
    const sent = api.sent(`GET ${base}/runs`).at(-1);
    expect(sent?.search).toContain("outcome=timeout");
  });

  test("an unknown outcome is dropped with a notice", async ({ page, api }) => {
    answerFunction(api);
    await page.goto(functionPath("runs/", "hello", "&outcome=exploded"));
    await expect(
      page.getByText(/does not know \(\s*exploded\s*\)/),
    ).toBeVisible();
    expect(api.sent(`GET ${base}/runs`).at(-1)?.search).not.toContain(
      "outcome",
    );
  });

  test("the run sheet shows escaped logs and fields behind a toggle", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`GET ${base}/runs`, { status: 200, body: listPage([run()]) });
    api.set(`GET ${base}/runs/${runId}`, { status: 200, body: runDetail() });
    await page.goto(functionPath("runs/", "hello", `&run=${runId}`));
    const sheet = page.getByRole("dialog", { name: runId });
    await expect(sheet.getByText("Succeeded")).toBeVisible();
    await expect(sheet.getByText("hello \\x1b[31mred\\x1b[0m")).toBeVisible();
    const toggle = sheet.getByRole("button", { name: "Fields" });
    await expect(toggle).toHaveAttribute("aria-expanded", "false");
    await toggle.click();
    await expect(sheet.getByText('"order": 7')).toBeVisible();
  });

  test("a missing run shows the not found state", async ({ page, api }) => {
    answerFunction(api);
    api.set(
      `GET ${base}/runs/${runId}`,
      problem(404, "function_run.not_found", "No run."),
    );
    await page.goto(functionPath("runs/", "hello", `&run=${runId}`));
    await expect(
      page.getByRole("dialog", { name: "Run not found" }),
    ).toBeVisible();
  });
});

test.describe("the invoke panel (AC-12)", () => {
  test("Send calls test_invoke and shows the answer as text", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`POST ${base}/test_invoke`, {
      status: 200,
      body: {
        run_id: runId,
        status: 201,
        headers: { "content-type": "application/json" },
        body: '{"ok":true,"html":"<b>x</b>"}',
        body_encoding: "utf8",
        duration_ms: 12,
        cold_start: false,
      },
    });
    await page.goto(functionPath("invoke/"));
    await page.getByLabel("Path").fill("/orders");
    await page.getByRole("button", { name: "Add header" }).click();
    await page.getByLabel("Header 1 name").fill("X-Test");
    await page.getByLabel("Header 1 value").fill("yes");
    await page.getByLabel("Body", { exact: true }).fill('{"a":1}');
    await page.getByRole("button", { name: "Send" }).click();
    await expect(page.getByText("201 Created")).toBeVisible();
    expect(api.sent(`POST ${base}/test_invoke`)[0].body).toEqual({
      method: "POST",
      path: "/orders",
      query: null,
      headers: { "X-Test": "yes" },
      body: '{"a":1}',
      body_encoding: "utf8",
    });
    const body = page.getByLabel("Answer body");
    await expect(body).toContainText('"html": "<b>x</b>"');
    await expect(body.locator("b")).toHaveCount(0);
    await expect(page.getByRole("link", { name: runId })).toBeVisible();
  });

  test("a bad path is refused before sending", async ({ page, api }) => {
    answerFunction(api);
    await page.goto(functionPath("invoke/"));
    await page.getByLabel("Path").fill("orders");
    await page.getByRole("button", { name: "Send" }).click();
    await expect(page.getByText("Start the path with /.")).toBeVisible();
    expect(api.sent(`POST ${base}/test_invoke`)).toHaveLength(0);
  });

  test("a problem answer shows its code, detail and hint", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(
      `POST ${base}/test_invoke`,
      problem(
        503,
        "function_call.not_deployed",
        "hello has no active deployment.",
        {
          hint: "Deploy it first.",
        },
      ),
    );
    await page.goto(functionPath("invoke/"));
    await page.getByRole("button", { name: "Send" }).click();
    const alert = page
      .getByRole("alert")
      .filter({ hasText: "function_call.not_deployed" });
    await expect(alert).toContainText("function_call.not_deployed");
    await expect(alert).toContainText("Deploy it first.");
  });

  test("a viewer gets a note instead of the form", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    answerFunction(api);
    await page.goto(functionPath("invoke/"));
    await expect(page.getByText(/needs the developer role/)).toBeVisible();
    await expect(page.getByRole("button", { name: "Send" })).toHaveCount(0);
  });
});

test.describe("live logs (AC-10, AC-18)", () => {
  test("every read asks the server's own window, newest first, and shows oldest at the top", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    const older = logEntry({ at: "2026-12-03T10:00:00Z", message: "first" });
    const newer = logEntry({
      at: "2026-12-03T10:00:05Z",
      message: "second",
      run_id: runId,
    });
    api.set("GET /v1/logs", { status: 200, body: listPage([newer, older]) });
    await page.goto(functionPath("logs/"));
    const log = page.getByRole("list", { name: "Function log" });
    await expect(log.getByText("second")).toBeVisible();
    const items = log.getByRole("listitem");
    await expect(items.nth(0)).toContainText("first");
    await expect(items.nth(1)).toContainText("second");
    const query = new URLSearchParams(api.sent("GET /v1/logs")[0].search);
    expect(query.get("function")).toBe(fnInfo().id);
    expect(query.get("order")).toBe("desc");
    expect(query.get("limit")).toBe("200");
    expect(query.has("since")).toBe(false);
    expect(query.has("until")).toBe(false);
    expect(query.has("level")).toBe(false);
    await expect(log.getByRole("link", { name: `Run ${runId}` })).toBeVisible();
  });

  test("a repeated entry is shown once across polls", async ({ page, api }) => {
    answerFunction(api);
    const one = logEntry({ message: "only once" });
    api.set("GET /v1/logs", { status: 200, body: listPage([one]) });
    await page.goto(functionPath("logs/"));
    await expect
      .poll(() => api.sent("GET /v1/logs").length, { timeout: 10_000 })
      .toBeGreaterThan(1);
    await expect(page.getByText("only once")).toHaveCount(1);
  });

  test("the level filter lives in the address and is sent", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    await page.goto(functionPath("logs/", "hello", "&level=warn"));
    await expect.poll(() => api.sent("GET /v1/logs").length).toBeGreaterThan(0);
    expect(api.sent("GET /v1/logs")[0].search).toContain("level=warn");
  });

  test("AC-10: Pause stops the reads, Resume reads at once, Clear empties the list", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set("GET /v1/logs", {
      status: 200,
      body: listPage([logEntry({ message: "before the pause" })]),
    });
    await page.goto(functionPath("logs/"));
    const log = page.getByRole("list", { name: "Function log" });
    await expect(log.getByText("before the pause")).toBeVisible();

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

    await page.getByRole("button", { name: "Clear" }).click();
    await expect(log.getByText("before the pause")).toHaveCount(0);
  });

  test("AC-10: a hidden browser tab makes no reads and reads once on return", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    await page.goto(functionPath("logs/"));
    await expect.poll(() => api.sent("GET /v1/logs").length).toBeGreaterThan(0);
    const setHidden = (hidden: boolean) =>
      page.evaluate((value) => {
        Object.defineProperty(document, "visibilityState", {
          configurable: true,
          get: () => (value ? "hidden" : "visible"),
        });
        document.dispatchEvent(new Event("visibilitychange"));
      }, hidden);
    await setHidden(true);
    const hidden = api.sent("GET /v1/logs").length;
    await page.waitForTimeout(4_000);
    expect(api.sent("GET /v1/logs").length).toBe(hidden);
    await setHidden(false);
    await expect
      .poll(() => api.sent("GET /v1/logs").length, { timeout: 2_000 })
      .toBeGreaterThan(hidden);
  });

  test("a too broad search stops following and offers Try again", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(
      "GET /v1/logs",
      problem(422, "logs.search_too_broad", "The search is too broad.", {
        hint: "Narrow the range.",
      }),
    );
    await page.goto(functionPath("logs/", "hello", "&q=a"));
    await expect(
      page.getByRole("alert").filter({ hasText: "too broad" }),
    ).toContainText("Narrow the range.");
    await expect(
      page.getByRole("status").filter({ hasText: "Stopped" }),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "Try again" })).toBeVisible();
  });
});

test.describe("triggers (AC-13)", () => {
  test("lists triggers and turns one off with the switch", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`GET ${base}/triggers`, {
      status: 200,
      body: { data: [trigger({ dropped_firings: 3 })] },
    });
    api.set(`PATCH ${base}/triggers/${triggerId}`, {
      status: 200,
      body: trigger({ enabled: false }),
    });
    await page.goto(functionPath("triggers/"));
    await expect(
      page.getByRole("heading", { name: "Triggers (1)" }),
    ).toBeVisible();
    await expect(page.getByText("3 firings were dropped")).toBeVisible();
    // Each control is named by the trigger, not its ID (spec 0068 verify).
    const toggle = page.getByRole("switch", { name: "On: Welcome new users" });
    await expect(toggle).toHaveAttribute("aria-checked", "true");
    await expect(
      page.getByRole("button", { name: "Edit trigger: Welcome new users" }),
    ).toBeVisible();
    await toggle.click();
    await expect
      .poll(() => api.sent(`PATCH ${base}/triggers/${triggerId}`).length)
      .toBe(1);
    expect(api.sent(`PATCH ${base}/triggers/${triggerId}`)[0].body).toEqual({
      enabled: false,
    });
  });

  test("Add trigger sends a cron trigger with its time zone", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(`POST ${base}/triggers`, {
      status: 201,
      body: trigger({
        kind: "cron",
        events: null,
        cron: "0 9 * * *",
        time_zone: "UTC",
      }),
    });
    await page.goto(functionPath("triggers/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add trigger" }).click();
    const dialog = page.getByRole("dialog", { name: "Add trigger" });
    await dialog.getByRole("combobox", { name: "Kind" }).click();
    await page.getByRole("option", { name: "Schedule (cron)" }).click();
    await dialog.getByLabel("Cron line").fill("0 9 * * *");
    await dialog.getByRole("button", { name: "Add trigger" }).click();
    await expect.poll(() => api.sent(`POST ${base}/triggers`).length).toBe(1);
    expect(api.sent(`POST ${base}/triggers`)[0].body).toEqual({
      kind: "cron",
      cron: "0 9 * * *",
      time_zone: "UTC",
      enabled: true,
    });
  });

  test("Edit sends only what changed, and Delete removes the trigger after a confirm", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    const key = `${base}/triggers/${triggerId}`;
    api.set(`GET ${base}/triggers`, {
      status: 200,
      body: { data: [trigger()] },
    });
    api.set(`PATCH ${key}`, { status: 200, body: trigger() });
    api.set(`DELETE ${key}`, { status: 204, body: null });
    await page.goto(functionPath("triggers/"));
    await hydrated(page);
    await page
      .getByRole("button", { name: "Edit trigger: Welcome new users" })
      .click();
    const dialog = page.getByRole("dialog", { name: "Edit trigger" });
    await dialog.getByLabel("Description (optional)").fill("Greets people");
    await dialog.getByRole("button", { name: /^Save/ }).click();
    await expect(dialog).toBeHidden();
    expect(api.sent(`PATCH ${key}`)[0].body).toEqual({
      description: "Greets people",
    });

    await page
      .getByRole("button", { name: "Delete trigger: Welcome new users" })
      .click();
    api.set(`GET ${base}/triggers`, { status: 200, body: { data: [] } });
    await page
      .getByRole("dialog", { name: "Delete this trigger?" })
      .getByRole("button", { name: "Delete trigger" })
      .click();
    await expect(
      page.getByRole("status").filter({ hasText: "deleted" }),
    ).toHaveText("The trigger was deleted.");
    expect(api.sent(`DELETE ${key}`)).toHaveLength(1);
    await expect(
      page.getByRole("heading", { name: "No triggers yet" }),
    ).toBeVisible();
  });

  test("a bad cron line from the server shows on its field", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set(
      `POST ${base}/triggers`,
      problem(
        422,
        "function_trigger.cron_invalid",
        "The cron line is not valid.",
      ),
    );
    await page.goto(functionPath("triggers/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add trigger" }).click();
    const dialog = page.getByRole("dialog", { name: "Add trigger" });
    await dialog.getByRole("combobox", { name: "Kind" }).click();
    await page.getByRole("option", { name: "Schedule (cron)" }).click();
    await dialog.getByLabel("Cron line").fill("61 * * * *");
    await dialog.getByRole("button", { name: "Add trigger" }).click();
    await expect(dialog.getByText("The cron line is not valid.")).toBeVisible();
  });
});

test.describe("the GitHub link (AC-14)", () => {
  test("with no App it points admins to Instance settings", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    await page.goto(functionPath("github/"));
    await expect(page.getByText("No GitHub App yet")).toBeVisible();
    await expect(
      page.getByRole("link", { name: /Instance settings/ }),
    ).toBeVisible();
  });

  test("a link shows its repository and Deploy now opens the build", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    api.set("GET /v1/github/app", {
      status: 200,
      body: {
        app: {
          app_id: 1,
          slug: "orvano-test",
          name: "Orvano test",
          owner: "acme",
          owner_type: "Organization",
          html_url: "https://github.com/apps/orvano-test",
          install_url: "https://github.com/apps/orvano-test/installations/new",
          settings_url:
            "https://github.com/organizations/acme/settings/apps/orvano-test",
          created_at: "2026-12-01T10:00:00Z",
        },
        webhook_url: "https://orvano.example.com/v1/github/webhook",
        last_delivery_at: null,
        public_url_check: { result: "likely", reason: "public" },
      },
    });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage([
        {
          id: 7,
          account: "acme",
          account_type: "Organization",
          repository_selection: "all",
          html_url: "https://github.com/acme",
        },
      ]),
    });
    api.set(`GET ${base}/github`, { status: 200, body: githubLink() });
    api.set(`POST ${base}/github/deploy`, {
      status: 202,
      body: build({ status: "queued" }),
    });
    await page.goto(functionPath("github/"));
    await expect(
      page.getByRole("link", { name: "acme/functions" }),
    ).toHaveAttribute("href", "https://github.com/acme/functions");
    await page.getByRole("button", { name: "Deploy now" }).click();
    await expect(page).toHaveURL(new RegExp(`build=${buildId}`));
  });

  test("Link, Change and Remove set, move and drop the link", async ({
    page,
    api,
  }) => {
    answerFunction(api);
    answerGitHubApp(api);
    const none = problem(404, "function_github_link.not_found", "No link.");
    api.set(`GET ${base}/github`, none);
    api.set("GET /v1/github/installations/7/repositories", {
      status: 200,
      body: listPage([
        {
          id: 42,
          full_name: "acme/functions",
          default_branch: "trunk",
          private: true,
          html_url: "https://github.com/acme/functions",
        },
      ]),
    });
    api.set(`POST ${base}/github`, { status: 200, body: githubLink() });
    api.set(`DELETE ${base}/github`, { status: 204, body: null });
    await page.goto(functionPath("github/"));
    await hydrated(page);
    await page.getByRole("radio", { name: /acme\/functions/ }).check();
    await expect(page.getByLabel("Branch")).toHaveValue("trunk");
    api.set(`GET ${base}/github`, { status: 200, body: githubLink() });
    await page.getByRole("button", { name: "Link", exact: true }).click();
    const said = page.getByRole("status").filter({ hasText: /link/ });
    await expect(said).toHaveText(
      "hello is linked to acme/functions on trunk. A push there deploys it.",
    );
    expect(api.sent(`POST ${base}/github`)[0].body).toEqual({
      repository: "acme/functions",
      branch: "trunk",
      folder: null,
    });

    await page.getByRole("button", { name: "Change", exact: true }).click();
    const form = page.getByRole("form", { name: "Change the link" });
    await expect(form.getByLabel("Folder (optional)")).toHaveValue("hello");
    await form.getByLabel("Branch").fill("release");
    await form.getByRole("button", { name: "Save link" }).click();
    await expect(said).toContainText("acme/functions on release.");
    expect(api.sent(`POST ${base}/github`)[1].body).toEqual({
      repository: "acme/functions",
      branch: "release",
      folder: "hello",
    });

    await page.getByRole("button", { name: "Remove link" }).click();
    api.set(`GET ${base}/github`, none);
    await page
      .getByRole("dialog", { name: "Remove the GitHub link?" })
      .getByRole("button", { name: "Remove link" })
      .click();
    await expect(said).toHaveText("The GitHub link was removed.");
    expect(api.sent(`DELETE ${base}/github`)).toHaveLength(1);
    await expect(
      page.getByRole("form", { name: "Link a repository" }),
    ).toBeVisible();
  });
});
