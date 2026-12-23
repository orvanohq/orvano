import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";
import type { AgentAuthorizationRequest, Project } from "@orvano/management";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, path } from "./helpers";

const redirect = "https://app.example.test/oauth/callback";

const registered: AgentAuthorizationRequest = {
  client: {
    id: "oac_01jf8k2m4q0000000000000000",
    client_id: "orvano_client_0123456789abcdef",
    name: "Claude <b>Code</b>",
    kind: "registered",
  },
  client_host: null,
  client_created_at: new Date(Date.now() - 3 * 60_000).toISOString(),
  redirect_uri: redirect,
  redirect_origin: "https://app.example.test",
  redirect_loopback: false,
  requested_scopes: ["database.read", "storage.write", "admin"],
  suggested_name: "Claude Code",
  resource: "https://orvano.test/mcp",
  client_ip: "198.51.100.7",
  approver_ip: "203.0.113.9",
  created_at: new Date(Date.now() - 2 * 60_000).toISOString(),
  expires_at: new Date(Date.now() + 8 * 60_000).toISOString(),
  status: "pending",
  request_tag: "dGFnLW9mLXRoZS1yZXF1ZXN0LXNob3duLW9uLXRoZS1wYWdl",
};

const published: AgentAuthorizationRequest = {
  ...registered,
  client: {
    ...registered.client,
    client_id: "https://tools.example.org/oauth/client.json",
    name: "Example tool",
    kind: "metadata_document",
  },
  client_host: "tools.example.org",
  client_created_at: null,
  redirect_origin: "http://127.0.0.1:33418",
  redirect_uri: "http://127.0.0.1:33418/callback",
  redirect_loopback: true,
};

const otherProject: Project = {
  ...sampleProject,
  id: "prj_01jf8k2m4q0000000000000009",
  name: "Second",
};

const ended = problem(
  404,
  "agent_authorization.not_found",
  "No sign in request is waiting in this browser.",
);

async function axe(page: Page) {
  const results = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
    .analyze();
  expect(results.violations.map((v) => v.id)).toEqual([]);
}

/** Stops the real navigation to the app, so the test can read where the page sent the browser. */
async function holdNavigation(page: Page) {
  await page.route("https://app.example.test/**", (route) =>
    route.fulfill({ status: 200, body: "back in the app" }),
  );
}

test.describe("Agent sign in consent (spec 0063, AC-22)", () => {
  test("a signed out visitor is sent to sign in and back", async ({
    page,
    api,
  }) => {
    api.signedOut();
    await page.goto(path("/authorize/"));
    await expect(page).toHaveURL(
      /\/console\/sign-in\/\?next=%2Fconsole%2Fauthorize%2F$/,
    );
  });

  test("an error fragment shows alone, signed out too, and reads nothing", async ({
    page,
    api,
  }) => {
    api.signedOut();
    await page.goto(`${path("/authorize/")}#error=invalid_redirect_uri`);
    await expect(
      page.getByRole("heading", { name: "This sign in cannot go on" }),
    ).toBeVisible();
    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "The app's return address does not match" }),
    ).toBeVisible();
    expect(api.sent("GET /v1/agent_authorization")).toHaveLength(0);
    await axe(page);
  });

  test("an ended request says so", async ({ page, api }) => {
    api.set("GET /v1/agent_authorization", ended);
    await page.goto(path("/authorize/"));
    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "This sign in request has ended" }),
    ).toBeVisible();
    await expect(
      page.getByRole("alert").filter({ hasText: "Start again from your app." }),
    ).toBeVisible();
    await axe(page);
  });

  test("an error fragment on an open page shows without a reload", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_authorization", ended);
    await page.goto(path("/authorize/"));
    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "This sign in request has ended" }),
    ).toBeVisible();
    await page.evaluate(() => {
      window.location.hash = "error=invalid_client";
    });
    await expect(
      page.getByRole("heading", { name: "This sign in cannot go on" }),
    ).toBeVisible();
  });

  test("a client registered a moment ago reads just now", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_authorization", {
      status: 200,
      body: { ...registered, client_created_at: new Date().toISOString() },
    });
    await page.goto(path("/authorize/"));
    await expect(
      page.getByText(
        "Orvano cannot verify this name. The app registered just now.",
      ),
    ).toBeVisible();
  });

  test("allows with the keyboard alone into the chosen project", async ({
    page,
    api,
  }) => {
    await holdNavigation(page);
    api.set("GET /v1/agent_authorization", { status: 200, body: registered });
    api.set("POST /v1/agent_authorization/approve", {
      status: 200,
      body: { status: "approved", redirect_to: `${redirect}?code=abc&state=s` },
    });
    await page.goto(path("/authorize/"));
    await hydrated(page);

    await expect(
      page.getByRole("heading", { name: "Connect an agent to Orvano?" }),
    ).toBeVisible();
    await expect(
      page.getByText(`Signed in as ${signedIn.account.email} (admin).`),
    ).toBeVisible();
    // The app's name is its own text, shown as text, and never verified.
    await expect(page.getByText("Claude <b>Code</b>")).toBeVisible();
    await expect(page.getByText("Name given by the app")).toBeVisible();
    await expect(
      page.getByText(/Orvano cannot verify this name/),
    ).toBeVisible();
    await expect(page.getByText("https://app.example.test")).toBeVisible();
    await expect(page.getByText("198.51.100.7")).toBeVisible();
    await expect(page.getByText("203.0.113.9")).toBeVisible();
    await expect(page.getByText(/runs on your own computer/)).toHaveCount(0);

    // The only project is chosen; the requested scopes are, but never admin.
    await expect(page.getByLabel("Project")).toContainText(sampleProject.name);
    await expect(page.getByLabel("Token name")).toHaveValue("Claude Code");
    await expect(
      page.getByRole("checkbox", { name: "Database read (database.read)" }),
    ).toBeChecked();
    await expect(
      page.getByRole("checkbox", { name: "Storage write (storage.write)" }),
    ).toBeChecked();
    await expect(page.getByLabel("Admin (admin)")).not.toBeChecked();
    await expect(
      page.getByText(/The app asked for admin access\./),
    ).toBeVisible();
    await expect(page.getByLabel("8 hours")).toBeChecked();
    await axe(page);

    // Allow comes before Deny for the keyboard, and Enter submits.
    await page.getByRole("button", { name: "Allow access" }).focus();
    await page.keyboard.press("Enter");

    await expect(page).toHaveURL(`${redirect}?code=abc&state=s`);
    const sent = api.sent("POST /v1/agent_authorization/approve");
    expect(sent).toHaveLength(1);
    expect(sent[0].headers["orvano-project"]).toBe(sampleProject.id);
    expect(sent[0].headers["orvano-csrf"]).toBeTruthy();
    expect(sent[0].body).toEqual({
      request_tag: registered.request_tag,
      name: "Claude Code",
      scopes: ["database.read", "storage.write"],
      expires_in_seconds: 28800,
      dry_run_only: false,
    });
  });

  test("a projects read that fails later keeps what the person chose", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_authorization", { status: 200, body: registered });
    await page.goto(path("/authorize/"));
    await hydrated(page);
    const write = page.getByRole("checkbox", {
      name: "Storage write (storage.write)",
    });
    const dry = page.getByRole("switch", { name: "Dry run only" });
    await write.uncheck();
    await dry.check();

    const reads = api.sent("GET /v1/projects").length;
    api.set("GET /v1/projects", problem(503, "internal.unavailable", "Down."));
    // Coming back to the tab reads the projects again.
    await page.evaluate(() =>
      window.dispatchEvent(new Event("visibilitychange")),
    );
    await expect
      .poll(() => api.sent("GET /v1/projects").length)
      .toBeGreaterThan(reads);
    // Long enough for the failure to reach the page.
    await page.waitForTimeout(300);
    await expect(write).not.toBeChecked();
    await expect(dry).toBeChecked();
  });

  test("a published client shows its host and the loopback warning", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_authorization", { status: 200, body: published });
    api.set("GET /v1/projects", {
      status: 200,
      body: listPage([sampleProject, otherProject]),
    });
    await page.goto(path("/authorize/"));
    await hydrated(page);

    await expect(page.getByText("Published by")).toBeVisible();
    await expect(page.getByText("tools.example.org")).toBeVisible();
    await expect(page.getByText(/runs on your own computer/)).toBeVisible();
    await expect(page.getByText("http://127.0.0.1:33418")).toBeVisible();
    await axe(page);

    // With two projects nothing is chosen, and allowing asks for one.
    await page.getByRole("button", { name: "Allow access" }).click();
    await expect(page.getByText("Choose a project.")).toBeVisible();
    expect(api.sent("POST /v1/agent_authorization/approve")).toHaveLength(0);
  });

  test("denies and returns to the app", async ({ page, api }) => {
    await holdNavigation(page);
    api.set("GET /v1/agent_authorization", { status: 200, body: registered });
    api.set("POST /v1/agent_authorization/deny", {
      status: 200,
      body: {
        status: "denied",
        redirect_to: `${redirect}?error=access_denied&state=s`,
      },
    });
    await page.goto(path("/authorize/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Deny" }).click();

    await expect(page).toHaveURL(`${redirect}?error=access_denied&state=s`);
    expect(api.sent("POST /v1/agent_authorization/approve")).toHaveLength(0);
  });

  test("a viewer may only deny", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/agent_authorization", { status: 200, body: registered });
    await page.goto(path("/authorize/"));
    await hydrated(page);

    await expect(
      page.getByText("You need the developer role to connect an agent."),
    ).toBeVisible();
    await expect(
      page.getByRole("button", { name: "Allow access" }),
    ).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Deny" })).toBeVisible();
    expect(api.sent("GET /v1/projects")).toHaveLength(0);
    await axe(page);
  });

  test("with no project it links to create one", async ({ page, api }) => {
    api.set("GET /v1/agent_authorization", { status: 200, body: registered });
    api.set("GET /v1/projects", { status: 200, body: listPage([]) });
    await page.goto(path("/authorize/"));
    await hydrated(page);

    await expect(
      page.getByRole("link", { name: "Create a project first" }),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "Deny" })).toBeVisible();
    await axe(page);
  });

  test("a failed decision shows as an alert", async ({ page, api }) => {
    api.set("GET /v1/agent_authorization", { status: 200, body: registered });
    api.set(
      "POST /v1/agent_authorization/approve",
      problem(
        409,
        "agent_authorization.decided",
        "This sign in request was already answered.",
      ),
    );
    await page.goto(path("/authorize/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Allow access" }).click();

    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "This sign in request was already answered" }),
    ).toBeVisible();
    await axe(page);
  });

  // covers: spec 0097, SR-02 (the page approved a request the browser no longer holds)
  test("a changed request says nothing was approved and to reload", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_authorization", { status: 200, body: registered });
    api.set(
      "POST /v1/agent_authorization/approve",
      problem(
        409,
        "agent_authorization.changed",
        "The sign in request waiting in this browser is not the one this page showed.",
      ),
    );
    await page.goto(path("/authorize/"));
    await hydrated(page);
    await page.getByRole("button", { name: "Allow access" }).click();

    const alert = page
      .getByRole("alert")
      .filter({ hasText: "Another sign in started in this browser" });
    await expect(alert).toBeVisible();
    await expect(alert).toContainText("Nothing was approved");
    await axe(page);
  });
});
