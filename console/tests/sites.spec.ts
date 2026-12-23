import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
  type ApiMock,
} from "./fixtures";
import { answerGitHubApp } from "./functions";
import { hydrated, projectPath } from "./helpers";
import {
  alias,
  answerSite,
  domain,
  prevId,
  previewId,
  prodId,
  site,
  siteDeployment,
  siteLink,
  sitePath,
} from "./sites";

const base = "/v1/sites/web";

function asViewer(api: ApiMock) {
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role: "viewer" },
  });
}

test.describe("the site list and New site (AC-1, AC-2)", () => {
  test("an empty project names the three ways to deploy and offers New site", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/sites/"));
    await expect(
      page.getByRole("heading", { level: 1, name: "Sites" }),
    ).toBeVisible();
    await expect(
      page.getByRole("heading", { name: "No sites yet" }),
    ).toBeVisible();
    await expect(page.getByText("orvano sites deploy")).toBeVisible();
    await expect(page.getByText(/linking a GitHub repository/)).toBeVisible();
    await expect(
      page.getByRole("navigation", { name: "Sites" }).getByRole("link", {
        name: "Domains",
      }),
    ).toHaveAttribute(
      "href",
      `/console/project/sites/domains/?project=${sampleProject.id}`,
    );
  });

  test("the table shows the framework and a safe production link", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/sites", {
      status: 200,
      body: listPage([
        site(),
        site({
          id: "sit_01jf8k2m4q0000000000000002",
          name: "docs",
          framework: "nextjs",
          url: null,
        }),
        site({
          id: "sit_01jf8k2m4q0000000000000003",
          name: "odd",
          url: "javascript:alert(1)",
        }),
      ]),
    });
    await page.goto(projectPath("/project/sites/"));
    const table = page.getByRole("table");
    const web = table.getByRole("row").filter({ hasText: "web" }).first();
    await expect(web).toContainText("Static");
    const link = web.getByRole("link", { name: /web\.sites\.example\.test/ });
    await expect(link).toHaveAttribute("target", "_blank");
    await expect(link).toHaveAttribute("rel", "noopener noreferrer");
    const docs = table.getByRole("row").filter({ hasText: "docs" });
    await expect(docs).toContainText("Next.js");
    await expect(docs).toContainText("No production deployment");
    const odd = table.getByRole("row").filter({ hasText: "odd" });
    await expect(odd.getByText("javascript:alert(1)")).toBeVisible();
    await expect(odd.getByRole("link", { name: /alert/ })).toHaveCount(0);
    // The panel lists the same sites.
    await expect(
      page
        .getByRole("navigation", { name: "Sites" })
        .getByRole("link", { name: "docs" }),
    ).toBeVisible();
  });

  test("New site checks the name as typed, puts a taken name on the field, then opens the site", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/sites",
      problem(409, "site.name_taken", "The project already has a site web."),
      { status: 201, body: site({ name: "shop", framework: "nextjs" }) },
    );
    answerSite(api, site({ name: "shop", framework: "nextjs" }), []);
    api.set("GET /v1/sites", { status: 200, body: listPage([]) });
    await page.goto(projectPath("/project/sites/"));
    await hydrated(page);
    await page
      .getByRole("main")
      .getByRole("button", { name: "New site" })
      .click();
    const dialog = page.getByRole("dialog", { name: "New site" });
    const name = dialog.getByLabel("Name");
    await name.fill("Bad--Name");
    await expect(dialog.getByText(/Use lowercase letters/)).toBeVisible();
    await name.fill("my--site");
    await expect(dialog.getByText("Do not use -- in a name.")).toBeVisible();
    await name.fill("web");
    await dialog.getByRole("button", { name: "Create site" }).click();
    await expect(
      dialog.getByText("This project already has a site with this name."),
    ).toBeVisible();
    await expect(name).toBeFocused();
    await name.fill("shop");
    await dialog.getByRole("combobox", { name: "Framework" }).click();
    await page.getByRole("option", { name: "Next.js" }).click();
    await dialog.getByRole("button", { name: "Create site" }).click();
    await expect(page).toHaveURL(/site=shop/);
    const sent = api.sent("POST /v1/sites");
    expect(sent[1].body).toEqual({ name: "shop", framework: "nextjs" });
    await expect(
      page.getByRole("heading", { level: 1, name: "shop" }),
    ).toBeVisible();
  });

  test("a viewer gets no New site", async ({ page, api }) => {
    asViewer(api);
    await page.goto(projectPath("/project/sites/"));
    await expect(
      page.getByRole("heading", { name: "No sites yet" }),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "New site" })).toHaveCount(0);
  });
});

test.describe("the site page, deployments, promote and roll back (AC-3 to AC-7)", () => {
  test("the header shows the production address, the short ID and the tabs", async ({
    page,
    api,
  }) => {
    answerSite(api);
    await page.goto(sitePath());
    await expect(
      page.getByRole("heading", { level: 1, name: "web" }),
    ).toBeVisible();
    await expect(page.getByText("sdp_01jf8k2m").first()).toBeVisible();
    const tabs = page.getByRole("navigation", { name: "Site pages" });
    await expect(
      tabs.getByRole("link", { name: "Deployments" }),
    ).toHaveAttribute("aria-current", "page");
    for (const [label, route] of [
      ["Previews", "previews/"],
      ["Environment", "environment/"],
      ["GitHub", "github/"],
      ["Settings", "settings/"],
    ]) {
      await expect(tabs.getByRole("link", { name: label })).toHaveAttribute(
        "href",
        `/console/project/sites/${route}?project=${sampleProject.id}&site=web`,
      );
    }
    await expect(page.getByRole("link", { name: "Open in Logs" })).toHaveCount(
      0,
    );
    const rows = page.getByRole("table").getByRole("row");
    await expect(rows.nth(1)).toContainText("Production");
    await expect(rows.nth(1)).toContainText("Ready");
    await expect(rows.nth(1)).toContainText("Upload");
    await expect(rows.nth(1)).toContainText("Member");
    await expect(rows.nth(1)).toContainText("20.0 KB, 12 files");
    await expect(rows.nth(2)).toContainText("Previous");
  });

  test("a Next.js site links its logs; a missing site shows not found", async ({
    page,
    api,
  }) => {
    answerSite(api, site({ framework: "nextjs" }));
    await page.goto(sitePath());
    await expect(
      page.getByRole("link", { name: "Open in Logs" }),
    ).toHaveAttribute(
      "href",
      `/console/project/logs/?project=${sampleProject.id}&service=sites`,
    );
    api.set(
      "GET /v1/sites/gone",
      problem(404, "site.not_found", "The project has no site gone."),
    );
    await page.goto(sitePath("", "gone"));
    await expect(
      page.getByRole("heading", { name: "Site not found" }),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "See all sites" }),
    ).toBeVisible();
  });

  test("Deploy a static zip as a single page app says where it serves", async ({
    page,
    api,
  }) => {
    answerSite(api);
    api.set(`POST ${base}/deployments`, {
      status: 201,
      body: siteDeployment({
        id: previewId,
        production: false,
        url: "https://sdp-01jfab12.web.sites.example.test",
      }),
    });
    await page.goto(sitePath());
    await hydrated(page);
    await page.getByRole("button", { name: "Deploy", exact: true }).click();
    const dialog = page.getByRole("dialog", { name: "Deploy web" });
    await expect(dialog).toContainText("the built output folder");
    await dialog.getByLabel("Archive").setInputFiles({
      name: "site.txt",
      mimeType: "text/plain",
      buffer: Buffer.from("x"),
    });
    await expect(
      dialog.getByText("Choose a .zip, .tar.gz or .tgz file."),
    ).toBeVisible();
    await dialog.getByLabel("Archive").setInputFiles({
      name: "site.zip",
      mimeType: "application/zip",
      buffer: Buffer.from("PK\u0003\u0004"),
    });
    await expect(dialog.getByLabel("Serve it on production")).not.toBeChecked();
    await dialog.getByLabel("Single page app").check();
    await dialog.getByRole("button", { name: "Deploy" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Deployed" }),
    ).toHaveText(
      "Deployed sdp_01jfab12; preview at https://sdp-01jfab12.web.sites.example.test.",
    );
    const sent = api.sent(`POST ${base}/deployments`)[0];
    expect(sent.search).toBe("?fallback=index.html&promote=false");
    expect(sent.headers["content-type"]).toMatch(/multipart\/form-data/);
  });

  test("a Next.js deploy to production opens its build log and the list polls", async ({
    page,
    api,
  }) => {
    const building = siteDeployment({
      id: previewId,
      kind: "nextjs",
      production: false,
      url: null,
      status: "building",
      promote_on_ready: true,
    });
    answerSite(api, site({ framework: "nextjs" }), [building]);
    api.set(`POST ${base}/deployments`, {
      status: 201,
      body: { ...building, status: "queued" },
    });
    api.set(`GET ${base}/deployments/${previewId}`, {
      status: 200,
      body: building,
    });
    api.set(`GET ${base}/deployments/${previewId}/logs`, {
      status: 200,
      body: {
        lines: [
          {
            seq: 1,
            stream: "stdout",
            text: "next \u001b[32mbuild\u001b[0m",
            at: "2026-12-02T10:00:02Z",
          },
        ],
        next_after: 1,
        done: true,
        truncated: false,
      },
    });
    await page.goto(sitePath());
    await hydrated(page);
    await expect(
      page.getByRole("table").getByText("Goes to production when ready"),
    ).toBeVisible();
    await page.getByRole("button", { name: "Deploy", exact: true }).click();
    const dialog = page.getByRole("dialog", { name: "Deploy web" });
    await expect(dialog).toContainText("output: 'standalone'");
    await expect(dialog.getByLabel("Single page app")).toHaveCount(0);
    await dialog.getByLabel("Archive").setInputFiles({
      name: "app.tgz",
      mimeType: "application/gzip",
      buffer: Buffer.from("x"),
    });
    await dialog
      .getByLabel("Serve it on production when its build is ready")
      .check();
    await dialog.getByRole("button", { name: "Deploy" }).click();
    await expect(page).toHaveURL(new RegExp(`deployment=${previewId}`));
    expect(api.sent(`POST ${base}/deployments`)[0].search).toBe(
      "?promote=true",
    );
    const sheet = page.getByRole("dialog", { name: previewId });
    await expect(sheet.getByText("next \\x1b[32mbuild\\x1b[0m")).toBeVisible();
    // The status line sits under the modal sheet: read it once the sheet is closed.
    await page.keyboard.press("Escape");
    await expect(
      page.getByRole("status").filter({ hasText: "Building" }),
    ).toHaveText("Building sdp_01jfab12; it goes to production when ready.");
    // While a deployment builds, the list reads again every 3 seconds.
    const before = api.sent(`GET ${base}/deployments`).length;
    await expect
      .poll(() => api.sent(`GET ${base}/deployments`).length, {
        timeout: 8_000,
      })
      .toBeGreaterThan(before);
  });

  test("a failed deployment says why in words; a static one has no build", async ({
    page,
    api,
  }) => {
    const failed = siteDeployment({
      id: previewId,
      kind: "nextjs",
      production: false,
      status: "failed",
      failure: { reason: "exit_code", exit_code: 3 },
      log_lines: 4,
    });
    answerSite(api, site({ framework: "nextjs" }), [
      failed,
      siteDeployment({
        id: "sdp_01jfcc00dd0000000000000004",
        production: false,
        status: "failed",
        failure: { reason: "queue_timeout", exit_code: null },
        kind: "nextjs",
      }),
    ]);
    api.set(`GET ${base}/deployments/${previewId}`, {
      status: 200,
      body: failed,
    });
    api.set(`GET ${base}/deployments/${previewId}/logs`, {
      status: 200,
      body: { lines: [], next_after: 0, done: true, truncated: false },
    });
    api.set(`GET ${base}/deployments/${prodId}`, {
      status: 200,
      body: siteDeployment(),
    });
    await page.goto(sitePath());
    const table = page.getByRole("table");
    await expect(
      table.getByText("The build command failed (exit 3)"),
    ).toBeVisible();
    await expect(
      table.getByText("The build waited too long to start"),
    ).toBeVisible();
    await table
      .getByRole("button", { name: `Build log of ${previewId}` })
      .click();
    const sheet = page.getByRole("dialog", { name: previewId });
    await expect(
      sheet.getByText("The build command failed (exit 3)"),
    ).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(sheet).toHaveCount(0);
    await expect(
      table.getByRole("button", { name: `Build log of ${previewId}` }),
    ).toBeFocused();

    await page.goto(sitePath("", "web", `&deployment=${prodId}`));
    await expect(
      page
        .getByRole("dialog", { name: prodId })
        .getByText(/This deployment has no build/),
    ).toBeVisible();

    api.set(
      `GET ${base}/deployments/sdp_01jfzzzzzz0000000000000009`,
      problem(404, "site_deployment.not_found", "No such deployment."),
    );
    await page.goto(
      sitePath("", "web", "&deployment=sdp_01jfzzzzzz0000000000000009"),
    );
    await expect(
      page.getByRole("dialog", { name: "Deployment not found" }),
    ).toBeVisible();
  });

  test("Promote names production's address, and Roll back returns to the previous one", async ({
    page,
    api,
  }) => {
    answerSite(api, site(), [
      siteDeployment(),
      siteDeployment({
        id: previewId,
        production: false,
        url: "https://sdp-01jfab12.web.sites.example.test",
      }),
    ]);
    api.set(`POST ${base}/deployments/${previewId}/promote`, {
      status: 200,
      body: site({
        production_deployment_id: previewId,
        previous_production_deployment_id: prodId,
      }),
    });
    api.set(`POST ${base}/rollback`, {
      status: 200,
      body: site({
        production_deployment_id: prevId,
        previous_production_deployment_id: null,
      }),
    });
    await page.goto(sitePath());
    await hydrated(page);
    // After the promote, the site reads with the new production.
    api.set(`GET ${base}`, {
      status: 200,
      body: site({
        production_deployment_id: previewId,
        previous_production_deployment_id: prodId,
      }),
    });
    await page.getByRole("button", { name: `Promote ${previewId}` }).click();
    const confirm = page.getByRole("dialog", { name: "Promote sdp_01jfab12?" });
    await expect(confirm).toContainText(
      "Visitors to https://web.sites.example.test will see this deployment at once. You can roll back.",
    );
    await confirm.getByRole("button", { name: "Promote" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Promoted" }),
    ).toHaveText("Promoted sdp_01jfab12, now on production.");
    expect(
      api.sent(`POST ${base}/deployments/${previewId}/promote`),
    ).toHaveLength(1);

    await page.getByRole("button", { name: "Roll back" }).click();
    const back = page.getByRole("dialog", { name: "Roll back production?" });
    await expect(back).toContainText("sdp_01jf8k2m");
    await back.getByRole("button", { name: "Roll back" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Rolled back" }),
    ).toHaveText("Rolled back. sdp_01jf9a7b is on production.");
    expect(api.sent(`POST ${base}/rollback`)).toHaveLength(1);
  });

  test("a refused promote shows the problem and reads the list again", async ({
    page,
    api,
  }) => {
    answerSite(api, site(), [
      siteDeployment(),
      siteDeployment({ id: previewId, production: false }),
    ]);
    api.set(
      `POST ${base}/deployments/${previewId}/promote`,
      problem(
        409,
        "site_deployment.not_ready",
        "The deployment is not ready.",
        {
          hint: "Wait for its build to finish.",
        },
      ),
    );
    await page.goto(sitePath());
    await hydrated(page);
    const reads = api.sent(`GET ${base}/deployments`).length;
    await page.getByRole("button", { name: `Promote ${previewId}` }).click();
    await page
      .getByRole("dialog", { name: "Promote sdp_01jfab12?" })
      .getByRole("button", { name: "Promote" })
      .click();
    await expect(page.getByRole("alert")).toContainText(
      "The deployment is not ready.",
    );
    await expect(page.getByRole("alert")).toContainText(
      "Wait for its build to finish.",
    );
    await expect
      .poll(() => api.sent(`GET ${base}/deployments`).length)
      .toBeGreaterThan(reads);
  });

  test("a viewer reads the deployments with no Deploy, Promote or Roll back", async ({
    page,
    api,
  }) => {
    asViewer(api);
    answerSite(api, site(), [
      siteDeployment(),
      siteDeployment({ id: previewId, production: false }),
    ]);
    await page.goto(sitePath());
    await expect(page.getByRole("table")).toBeVisible();
    await expect(page.getByText(/You can read deployments/)).toBeVisible();
    await expect(
      page.getByRole("button", { name: "Deploy", exact: true }),
    ).toHaveCount(0);
    await expect(page.getByRole("button", { name: /^Promote/ })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Roll back" })).toHaveCount(
      0,
    );
  });
});

test.describe("previews, environment, GitHub and settings (AC-8 to AC-11)", () => {
  test("Previews lists the aliases; with no link the empty state links the GitHub tab", async ({
    page,
    api,
  }) => {
    answerSite(api);
    api.set(`GET ${base}/github`, {
      status: 200,
      body: siteLink(),
    });
    api.set(`GET ${base}/aliases`, {
      status: 200,
      body: listPage([
        alias(),
        alias({
          label: "pr-12",
          kind: "pull_request",
          pull_request: 12,
          branch: "fix/nav",
          url: null,
          deployment_id: null,
          closed: true,
        }),
      ]),
    });
    await page.goto(sitePath("previews/"));
    const table = page.getByRole("table");
    const branch = table.getByRole("row").filter({ hasText: "feature-login" });
    await expect(branch).toContainText("Branch");
    await expect(
      branch.getByRole("link", { name: /^sdp_01jfab12, deployment of / }),
    ).toHaveAttribute(
      "href",
      `/console/project/sites/?project=${sampleProject.id}&site=web&deployment=${previewId}`,
    );
    const pr = table.getByRole("row").filter({ hasText: "pr-12" });
    await expect(pr).toContainText("Pull request #12");
    await expect(pr).toContainText("Waiting for a ready deployment");
    await expect(pr).toContainText("Closed");

    api.set(`GET ${base}/aliases`, { status: 200, body: listPage([]) });
    api.set(
      `GET ${base}/github`,
      problem(404, "site_github_link.not_found", "No link."),
    );
    await page.goto(sitePath("previews/"));
    await expect(
      page.getByRole("link", { name: "Link a GitHub repository" }),
    ).toHaveAttribute(
      "href",
      `/console/project/sites/github/?project=${sampleProject.id}&site=web`,
    );
  });

  test("Environment checks names as typed and saves one map on its own", async ({
    page,
    api,
  }) => {
    answerSite(api);
    api.set(`PATCH ${base}`, {
      status: 200,
      body: site({
        env_production: {
          API_URL: "https://api.example.test",
          FEATURE: "on",
        },
      }),
    });
    await page.goto(sitePath("environment/"));
    await hydrated(page);
    await expect(page.getByRole("link", { name: "Secrets" })).toHaveAttribute(
      "href",
      `/console/project/functions/secrets/?project=${sampleProject.id}`,
    );
    const production = page.getByRole("region", { name: "Production" });
    await expect(production.getByLabel("Name 1")).toHaveValue("API_URL");
    await production.getByRole("button", { name: "Add variable" }).click();
    const name = production.getByLabel("Name 2");
    await expect(name).toBeFocused();
    await name.fill("ORVANO_X");
    await expect(
      production.getByText("Names starting with ORVANO_ are Orvano's own."),
    ).toBeVisible();
    await name.fill("API_URL");
    await expect(
      production.getByText("This name is already in the list."),
    ).toBeVisible();
    await name.fill("lower");
    await expect(production.getByText(/Use capital letters/)).toBeVisible();
    await name.fill("FEATURE");
    await production.getByLabel("Value 2").fill("on");
    await production.getByRole("button", { name: "Save production" }).click();
    await expect(
      production.getByRole("status").filter({ hasText: "saved" }),
    ).toHaveText("Production environment saved.");
    expect(api.sent(`PATCH ${base}`)[0].body).toEqual({
      env_production: { API_URL: "https://api.example.test", FEATURE: "on" },
    });
  });

  test("Environment shows site.env_invalid and holds a move with unsaved changes", async ({
    page,
    api,
  }) => {
    answerSite(api);
    api.set(
      `PATCH ${base}`,
      problem(422, "site.env_invalid", "FEATURE breaks a rule: too long."),
    );
    await page.goto(sitePath("environment/"));
    await hydrated(page);
    const preview = page.getByRole("region", { name: "Preview" });
    await preview.getByRole("button", { name: "Add variable" }).click();
    await preview.getByLabel("Name 1").fill("FEATURE");
    await preview.getByRole("button", { name: "Save preview" }).click();
    await expect(preview.getByRole("alert")).toContainText(
      "FEATURE breaks a rule: too long.",
    );
    await page
      .getByRole("navigation", { name: "Site pages" })
      .getByRole("link", { name: "Settings" })
      .click();
    const ask = page.getByRole("dialog", { name: "Discard unsaved changes?" });
    await expect(ask).toBeVisible();
    await ask.getByRole("button", { name: "Cancel" }).click();
    await expect(page).toHaveURL(/environment/);
  });

  test("a viewer reads the environment with no save", async ({ page, api }) => {
    asViewer(api);
    answerSite(api);
    await page.goto(sitePath("environment/"));
    const production = page.getByRole("region", { name: "Production" });
    await expect(production.getByLabel("Name 1")).toHaveAttribute(
      "readonly",
      "",
    );
    await expect(
      page.getByRole("button", { name: "Save production" }),
    ).toHaveCount(0);
  });

  test("GitHub links a repository with the production branch prefilled, then Deploy now", async ({
    page,
    api,
  }) => {
    answerSite(api);
    answerGitHubApp(api);
    api.set(
      `GET ${base}/github`,
      problem(404, "site_github_link.not_found", "No link."),
      { status: 200, body: siteLink() },
    );
    api.set("GET /v1/github/installations/7/repositories", {
      status: 200,
      body: listPage([
        {
          id: 42,
          full_name: "acme/web",
          default_branch: "trunk",
          private: true,
          html_url: "https://github.com/acme/web",
        },
      ]),
    });
    api.set(`POST ${base}/github`, { status: 200, body: siteLink() });
    api.set(`POST ${base}/github/deploy`, {
      status: 200,
      body: { branch: "main", commit: "abcdef1234567", target: "production" },
    });
    await page.goto(sitePath("github/"));
    await hydrated(page);
    await page.getByRole("radio", { name: /acme\/web/ }).check();
    await expect(page.getByLabel("Production branch")).toHaveValue("trunk");
    await page.getByRole("combobox", { name: "Previews" }).click();
    await page.getByRole("option", { name: "Only pull requests" }).click();
    await page.getByRole("button", { name: "Link", exact: true }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "linked" }),
    ).toContainText("web is linked to acme/web");
    expect(api.sent(`POST ${base}/github`)[0].body).toEqual({
      repository: "acme/web",
      production_branch: "trunk",
      folder: null,
      previews: "pull_requests",
    });
    await expect(page.getByText("Linked repository")).toBeVisible();
    await page.getByRole("button", { name: "Deploy now" }).click();
    await expect(page).toHaveURL(/started=abcdef1/);
    await expect(
      page.getByRole("status").filter({ hasText: "Started" }),
    ).toContainText("commit abcdef1 from GitHub");
    expect(api.sent(`POST ${base}/github/deploy`)[0].body).toEqual({});

    // The job makes the deployment later: the list reads again until it shows, then the address drops the commit.
    api.set(`GET ${base}/deployments`, {
      status: 200,
      body: listPage([
        siteDeployment({
          id: previewId,
          production: false,
          status: "queued",
          source: "github",
          git: {
            repository: "acme/web",
            branch: "trunk",
            commit: "abcdef1234567",
            pushed_at: "2026-12-02T10:05:00.000000Z",
            target: "production",
          },
        }),
        siteDeployment(),
      ]),
    });
    await expect(
      page.getByRole("status").filter({ hasText: "of commit" }),
    ).toContainText("of commit abcdef1 started", { timeout: 10_000 });
    await expect(page).not.toHaveURL(/started=/);
  });

  test("GitHub Change moves the link and Remove drops it after a confirm", async ({
    page,
    api,
  }) => {
    answerSite(api);
    answerGitHubApp(api);
    api.set(`GET ${base}/github`, { status: 200, body: siteLink() });
    api.set("GET /v1/github/installations/7/repositories", {
      status: 200,
      body: listPage([]),
    });
    api.set(`POST ${base}/github`, { status: 200, body: siteLink() });
    api.set(`DELETE ${base}/github`, { status: 204, body: null });
    await page.goto(sitePath("github/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Change", exact: true }).click();
    const form = page.getByRole("form", { name: "Change the link" });
    await form.getByLabel("Production branch").fill("release");
    await form.getByRole("button", { name: "Save link" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "linked" }),
    ).toContainText("web is linked to acme/web");
    expect(api.sent(`POST ${base}/github`)[0].body).toMatchObject({
      repository: "acme/web",
      production_branch: "release",
    });

    await page.getByRole("button", { name: "Remove link" }).click();
    const dialog = page.getByRole("dialog", {
      name: "Remove the GitHub link?",
    });
    await expect(dialog).toContainText("Its deployments stay.");
    api.set(
      `GET ${base}/github`,
      problem(404, "site_github_link.not_found", "No link."),
    );
    await dialog.getByRole("button", { name: "Remove link" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "removed" }),
    ).toHaveText("The GitHub link was removed.");
    expect(api.sent(`DELETE ${base}/github`)).toHaveLength(1);
  });

  test("Deployments shows a started commit only when it is a commit", async ({
    page,
    api,
  }) => {
    answerSite(api);
    await page.goto(sitePath("", "web", "&started=%3Cb%3Ehi"));
    await hydrated(page);
    await expect(
      page.getByRole("heading", { name: "Deployments" }),
    ).toBeVisible();
    await expect(page.getByText("Started a deployment")).toHaveCount(0);
  });

  test("Settings saves the framework and lists the site's domains", async ({
    page,
    api,
  }) => {
    answerSite(api);
    api.set("GET /v1/domains", {
      status: 200,
      body: listPage([
        domain(),
        domain({
          id: "dom_01jf8k2m4q0000000000000002",
          domain: "api.example.com",
          target: {
            kind: "function",
            site: null,
            deployment_id: null,
            function: "hello",
          },
        }),
      ]),
    });
    api.set(`PATCH ${base}`, {
      status: 200,
      body: site({ framework: "nextjs" }),
    });
    await page.goto(sitePath("settings/"));
    await hydrated(page);
    await page.getByRole("combobox", { name: "Framework" }).click();
    await page.getByRole("option", { name: "Next.js" }).click();
    await page.getByRole("button", { name: "Save framework" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Framework saved" }),
    ).toHaveText("Framework saved: Next.js. The next deployment uses it.");
    expect(api.sent(`PATCH ${base}`)[0].body).toEqual({ framework: "nextjs" });
    const domains = page.getByRole("region", { name: "Domains on this site" });
    await expect(
      domains.getByRole("link", { name: "www.example.com" }),
    ).toBeVisible();
    await expect(domains.getByText("api.example.com")).toHaveCount(0);
    await domains.getByRole("button", { name: "Add a domain" }).click();
    const dialog = page.getByRole("dialog", { name: "Add domain" });
    await expect(dialog.getByRole("radio", { name: "A site" })).toBeChecked();
    await expect(
      dialog.getByRole("combobox", { name: "Site", exact: true }),
    ).toContainText("web");
  });

  test("Delete site takes the typed name, then the list says so", async ({
    page,
    api,
  }) => {
    answerSite(api);
    api.set(`DELETE ${base}`, { status: 204 });
    await page.goto(sitePath("settings/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Delete site" }).click();
    const dialog = page.getByRole("dialog", { name: "Delete web?" });
    await expect(dialog).toContainText("custom domains are detached");
    await dialog.getByRole("textbox").fill("web");
    await dialog.getByRole("button", { name: "Delete" }).click();
    await expect(page).toHaveURL(/deleted=web/);
    await expect(
      page.getByRole("status").filter({ hasText: "deleted" }),
    ).toHaveText("The site web was deleted.");
    await expect(
      page.getByRole("heading", { level: 1, name: "Sites" }),
    ).toBeFocused();
  });
});

test.describe("the Domains page (AC-12)", () => {
  test("lists domains in words and opens a domain's records with copy buttons", async ({
    page,
    api,
  }) => {
    const pending = domain();
    api.set("GET /v1/domains", {
      status: 200,
      body: listPage([
        pending,
        domain({
          id: "dom_01jf8k2m4q0000000000000002",
          domain: "pinned.example.com",
          status: "verified",
          active: true,
          target: {
            kind: "site",
            site: "web",
            deployment_id: prodId,
            function: null,
          },
          verification: {
            ...pending.verification,
            checked_at: "2026-12-02T10:00:00Z",
            result: "verified",
          },
        }),
      ]),
    });
    api.set(`GET /v1/domains/${pending.domain}`, {
      status: 200,
      body: pending,
    });
    api.set(
      `POST /v1/domains/${pending.domain}/verify`,
      problem(
        429,
        "domain.verify_too_soon",
        "Checked a moment ago.",
        {},
        {
          "Retry-After": "30",
        },
      ),
    );
    await page.goto(projectPath("/project/sites/domains/"));
    await hydrated(page);
    const table = page.getByRole("table");
    const first = table.getByRole("row").filter({ hasText: "www.example.com" });
    await expect(first).toContainText("Pending verification");
    await expect(first).toContainText("Not serving");
    await expect(first).toContainText("Site web");
    const second = table
      .getByRole("row")
      .filter({ hasText: "pinned.example.com" });
    await expect(second).toContainText("Site web, pinned to sdp_01jf8k2m");
    await expect(second).toContainText("Serving");
    await expect(second).toContainText("Record found");

    await first.getByRole("button", { name: "www.example.com" }).click();
    const sheet = page.getByRole("dialog", { name: "www.example.com" });
    await expect(sheet).toContainText("_orvano-challenge.www.example.com");
    await expect(sheet).toContainText("orvano-verify=abc123");
    await expect(
      sheet.getByRole("button", { name: "Copy the TXT record's value" }),
    ).toBeVisible();
    await expect(
      sheet.getByRole("button", { name: "Copy the CNAME record's value" }),
    ).toBeVisible();
    await sheet.getByRole("button", { name: "Verify now" }).click();
    await expect(sheet.getByRole("alert")).toContainText(
      "Checked a moment ago.",
    );
    await expect(sheet.getByRole("alert")).toContainText("Wait 30 seconds");
    await page.keyboard.press("Escape");
    await expect(
      first.getByRole("button", { name: "www.example.com" }),
    ).toBeFocused();
  });

  test("Add domain with a function target opens the new domain; Remove warns and closes it", async ({
    page,
    api,
  }) => {
    const added = domain({
      domain: "api.example.com",
      target: {
        kind: "function",
        site: null,
        deployment_id: null,
        function: "hello",
      },
    });
    api.set("GET /v1/functions", {
      status: 200,
      body: listPage([
        {
          id: "fnc_01jf8k2m4q0000000000000001",
          name: "hello",
          runtime: "node22",
          created_at: "2026-12-01T10:00:00Z",
          updated_at: "2026-12-01T10:00:00Z",
          latest_build: null,
          timeout_ms: 10_000,
          memory_mb: 256,
          concurrency: 5,
          active_deployment: null,
          invoke: [],
        },
      ]),
    });
    api.set(
      "POST /v1/domains",
      problem(409, "domain.already_added", "This project already has it."),
      { status: 201, body: added },
    );
    api.set(`GET /v1/domains/${added.domain}`, { status: 200, body: added });
    api.set(`DELETE /v1/domains/${added.domain}`, { status: 204 });
    await page.goto(projectPath("/project/sites/domains/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Add domain" }).click();
    const dialog = page.getByRole("dialog", { name: "Add domain" });
    await dialog.getByLabel("Domain").fill("api.example.com");
    await dialog.getByRole("radio", { name: "A function" }).check();
    await dialog.getByRole("button", { name: "Add domain" }).click();
    await expect(dialog.getByText("Pick a function.")).toBeVisible();
    await dialog.getByRole("combobox", { name: "Function" }).click();
    await page.getByRole("option", { name: "hello" }).click();
    await dialog.getByRole("button", { name: "Add domain" }).click();
    await expect(
      dialog.getByText("This project already has it."),
    ).toBeVisible();
    await dialog.getByRole("button", { name: "Add domain" }).click();
    expect(api.sent("POST /v1/domains")[1].body).toEqual({
      domain: "api.example.com",
      target: { function: "hello" },
    });
    const sheet = page.getByRole("dialog", { name: "api.example.com" });
    await expect(sheet).toBeVisible();
    await expect(page).toHaveURL(/domain=api\.example\.com/);
    await sheet.getByRole("button", { name: "Remove" }).click();
    const confirm = page.getByRole("dialog", {
      name: "Remove api.example.com?",
    });
    await expect(confirm).toContainText("You can add it again later.");
    await confirm.getByRole("button", { name: "Remove domain" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "removed" }),
    ).toHaveText("api.example.com was removed.");
    await expect(page).not.toHaveURL(/domain=/);
  });

  test("Change target detaches with none", async ({ page, api }) => {
    const pending = domain();
    api.set("GET /v1/domains", { status: 200, body: listPage([pending]) });
    api.set(`GET /v1/domains/${pending.domain}`, {
      status: 200,
      body: pending,
    });
    api.set(`PATCH /v1/domains/${pending.domain}`, {
      status: 200,
      body: { ...pending, target: null },
    });
    await page.goto(
      `${projectPath("/project/sites/domains/")}&domain=${pending.domain}`,
    );
    await hydrated(page);
    const sheet = page.getByRole("dialog", { name: pending.domain });
    await sheet.getByRole("button", { name: "Change target" }).click();
    const dialog = page.getByRole("dialog", { name: "Change target" });
    await expect(dialog.getByRole("radio", { name: "A site" })).toBeChecked();
    await dialog.getByRole("radio", { name: "None" }).check();
    await dialog.getByRole("button", { name: "Save target" }).click();
    expect(api.sent(`PATCH /v1/domains/${pending.domain}`)[0].body).toEqual({
      target: null,
    });
    await expect(
      sheet.getByRole("status").filter({ hasText: "points at" }),
    ).toHaveText("www.example.com now points at: No target.");
    await expect(
      sheet.getByRole("button", { name: "Change target" }),
    ).toBeFocused();
  });

  test("a viewer reads the domains with no Add, Verify or Remove", async ({
    page,
    api,
  }) => {
    asViewer(api);
    const pending = domain();
    api.set("GET /v1/domains", { status: 200, body: listPage([pending]) });
    api.set(`GET /v1/domains/${pending.domain}`, {
      status: 200,
      body: pending,
    });
    await page.goto(
      `${projectPath("/project/sites/domains/")}&domain=${pending.domain}`,
    );
    const sheet = page.getByRole("dialog", { name: pending.domain });
    await expect(sheet).toContainText("orvano-verify=abc123");
    await expect(sheet.getByRole("button", { name: "Verify now" })).toHaveCount(
      0,
    );
    await page.keyboard.press("Escape");
    await expect(page.getByRole("button", { name: "Add domain" })).toHaveCount(
      0,
    );
  });
});
