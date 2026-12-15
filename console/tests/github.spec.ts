import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type {
  GitHubAppStatus,
  GitHubDeliveries,
  GitHubInstallation,
} from "@orvano/management";

import {
  expect,
  noGitHubApp,
  page as listPage,
  problem,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, path } from "./helpers";

const settingsPath = path("/settings/");
const actionUrl = "https://github.com/settings/apps/new?state=test-state";
const manifest = JSON.stringify({
  name: "Orvano orvano.example.com",
  url: "https://orvano.example.com",
});

const withApp: GitHubAppStatus = {
  app: {
    app_id: 42,
    slug: "orvano-acme",
    name: "Orvano acme",
    owner: "acme-inc",
    owner_type: "organization",
    html_url: "https://github.com/apps/orvano-acme",
    install_url: "https://github.com/apps/orvano-acme/installations/new",
    settings_url:
      "https://github.com/organizations/acme-inc/settings/apps/orvano-acme",
    created_at: "2026-12-01T10:00:00.000000Z",
  },
  webhook_url: noGitHubApp.webhook_url,
  last_delivery_at: null,
  public_url_check: noGitHubApp.public_url_check,
};

const installations: GitHubInstallation[] = [
  {
    id: 1001,
    account: "acme-inc",
    account_type: "organization",
    repository_selection: "selected",
    html_url:
      "https://github.com/organizations/acme-inc/settings/installations/1001",
    pull_request_comments: true,
  },
  {
    id: 1002,
    account: "ada",
    account_type: "user",
    repository_selection: "all",
    html_url: "https://github.com/settings/installations/1002",
    pull_request_comments: true,
  },
];

function check(result: string, reason: string): GitHubAppStatus {
  return { ...noGitHubApp, public_url_check: { result, reason } };
}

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

function section(page: Page) {
  return page.getByRole("region", { name: "GitHub", exact: true });
}

test.describe("instance settings, GitHub", () => {
  test("with no App an admin sees the webhook URL, the check and the create form", async ({
    page,
  }) => {
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(github.getByText(noGitHubApp.webhook_url)).toBeVisible();
    await expect(github.getByText("GitHub can likely reach it")).toBeVisible();
    await expect(
      github.getByText(noGitHubApp.public_url_check.reason),
    ).toBeVisible();
    await expect(
      github.getByRole("radio", { name: "My personal GitHub account" }),
    ).toBeChecked();
    await expect(
      github.getByRole("textbox", { name: "Organization" }),
    ).toHaveCount(0);
    await expect(github.getByLabel("App name")).toBeVisible();
    await expect(
      github.getByText(/GitHub's page says so: come back and start again/),
    ).toBeVisible();
    await expect(
      github.getByRole("button", { name: "Create GitHub App" }),
    ).toBeEnabled();
    await axe(page);
  });

  test("Create GitHub App starts the flow and posts the manifest to GitHub", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/github/app/manifest", {
      status: 200,
      body: {
        action_url: actionUrl,
        manifest,
        expires_at: "2026-12-13T11:00:00.000000Z",
      },
    });
    let posted: { method: string; body: string | null } | null = null;
    await page.route("https://github.com/**", async (route) => {
      posted = {
        method: route.request().method(),
        body: route.request().postData(),
      };
      await route.fulfill({
        status: 200,
        contentType: "text/html",
        body: "<!doctype html><title>GitHub</title><p>Create GitHub App</p>",
      });
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await github.getByRole("radio", { name: "A GitHub organization" }).check();
    await github
      .getByRole("textbox", { name: "Organization" })
      .fill("acme-inc");
    await github.getByLabel("App name").fill("Orvano acme");
    await github.getByRole("button", { name: "Create GitHub App" }).click();

    await expect(page).toHaveURL(actionUrl);
    expect(api.sent("POST /v1/github/app/manifest")[0]!.body).toEqual({
      owner: "organization",
      organization: "acme-inc",
      name: "Orvano acme",
    });
    expect(posted).not.toBeNull();
    expect(posted!.method).toBe("POST");
    expect(new URLSearchParams(posted!.body ?? "").get("manifest")).toBe(
      manifest,
    );
    expect([...new URLSearchParams(posted!.body ?? "").keys()]).toEqual([
      "manifest",
    ]);
  });

  test("a personal account sends only the owner, and a bad organization name stays in the browser", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/github/app/manifest",
      problem(409, "github.app_exists", "A GitHub App is already set up."),
    );
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await github.getByRole("radio", { name: "A GitHub organization" }).check();
    await github.getByRole("textbox", { name: "Organization" }).fill("-bad-");
    await github.getByRole("button", { name: "Create GitHub App" }).click();
    await expect(
      github.getByText(/Enter the organization's GitHub name/),
    ).toBeVisible();
    await expect(
      github.getByRole("textbox", { name: "Organization" }),
    ).toBeFocused();
    expect(api.sent("POST /v1/github/app/manifest")).toHaveLength(0);

    await github
      .getByRole("radio", { name: "My personal GitHub account" })
      .check();
    await github.getByRole("button", { name: "Create GitHub App" }).click();
    await expect(
      github.getByRole("alert").filter({
        hasText: "A GitHub App is already set up",
      }),
    ).toBeVisible();
    expect(api.sent("POST /v1/github/app/manifest")[0]!.body).toEqual({
      owner: "user",
    });
  });

  test("an unreachable public URL turns the button off and shows the CI notice", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", {
      status: 200,
      body: check("unreachable", "localhost points at this machine."),
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(github.getByText("GitHub cannot reach it")).toBeVisible();
    const create = github.getByRole("button", { name: "Create GitHub App" });
    await expect(create).toBeDisabled();
    await expect(create).toHaveAccessibleDescription(
      "Give the instance a public URL first.",
    );
    await expect(
      github.getByText(
        "GitHub cannot reach this instance, so it cannot send pushes here.",
      ),
    ).toBeVisible();
    await expect(github.getByText("orvano functions deploy")).toBeVisible();
    await expect(github.getByText("ORVANO_TOKEN")).toBeVisible();
    await expect(
      github.getByRole("link", { name: "How to deploy from CI" }),
    ).toHaveAttribute("href", "/docs/functions/github-deploys/#deploy-from-ci");
    await axe(page);
  });

  test("an unlikely public URL warns but lets the admin continue", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", {
      status: 200,
      body: check("unlikely", "orvano.lan resolves to a private address."),
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(
      github.getByText("GitHub probably cannot reach it"),
    ).toBeVisible();
    await expect(
      github.getByText(/GitHub probably cannot reach this instance\. You can/),
    ).toBeVisible();
    await expect(
      github.getByRole("link", { name: "How to deploy from CI" }),
    ).toBeVisible();
    await expect(
      github.getByRole("button", { name: "Create GitHub App" }),
    ).toBeEnabled();
    await axe(page);
  });

  test("?github=created shows a success status and cleans the address", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage([]),
    });
    await page.goto(`${settingsPath}?github=created`);
    await hydrated(page);
    const github = section(page);
    await expect(
      github.getByRole("status").filter({ hasText: "GitHub App created." }),
    ).toBeVisible();
    await expect(page).toHaveURL(/\/console\/settings\/$/);
    await axe(page);
  });

  for (const [reason, words] of [
    ["state_invalid", "The request expired, was used already"],
    ["app_exists", "This instance already has its GitHub App"],
    ["exchange_failed", "Orvano could not fetch or check its keys"],
    ["something_new", "Something went wrong on the way back from GitHub"],
  ] as const) {
    test(`?github_error=${reason} shows the error in words`, async ({
      page,
    }) => {
      await page.goto(`${settingsPath}?github_error=${reason}`);
      await hydrated(page);
      await expect(
        section(page).getByRole("alert").filter({ hasText: words }),
      ).toBeVisible();
      await expect(page).toHaveURL(/\/console\/settings\/$/);
      if (reason === "state_invalid") {
        await axe(page);
      }
    });
  }

  test("?installation_id= reads the installations again", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage(installations),
    });
    await page.goto(
      `${settingsPath}?installation_id=1001&setup_action=install`,
    );
    await hydrated(page);
    await expect(
      section(page).getByRole("cell", { name: "acme-inc (organization)" }),
    ).toBeVisible();
    expect(
      api.sent("GET /v1/github/installations").length,
    ).toBeGreaterThanOrEqual(1);
    await expect(page).toHaveURL(/\/console\/settings\/$/);
  });

  test("with an App it shows the App, Install on GitHub and the installations", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", {
      status: 200,
      body: { ...withApp, last_delivery_at: "2026-12-10T09:00:00.000000Z" },
    });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage(installations),
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(
      github.getByRole("link", { name: "Orvano acme" }),
    ).toHaveAttribute("href", withApp.app!.html_url);
    await expect(
      github.getByText("acme-inc (organization)").first(),
    ).toBeVisible();
    await expect(github.getByText(/^Dec 1, /)).toBeVisible();
    await expect(
      github.locator("time[datetime='2026-12-10T09:00:00.000Z']"),
    ).toBeVisible();
    await expect(
      github.getByRole("link", { name: "Install on GitHub" }),
    ).toHaveAttribute("href", withApp.app!.install_url);

    const table = github.getByRole("table", {
      name: "Installations of the GitHub App",
    });
    await expect(table.getByRole("row")).toHaveCount(3);
    await expect(table.getByText("Selected repositories")).toBeVisible();
    await expect(table.getByText("All repositories")).toBeVisible();
    await expect(
      table.getByRole("link", { name: "Manage ada on GitHub" }),
    ).toHaveAttribute("href", installations[1]!.html_url);
    await expect(
      github.getByRole("button", { name: "Create GitHub App" }),
    ).toHaveCount(0);
    await axe(page);
  });

  test("an installation without the pull requests permission gets a notice with the docs and its review link", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage([
        installations[0]!,
        { ...installations[1]!, pull_request_comments: false },
      ]),
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(
      github.getByText("Pull request previews need a new permission"),
    ).toBeVisible();
    await expect(
      github.getByRole("link", { name: "How to update the App" }),
    ).toHaveAttribute(
      "href",
      "/docs/sites/github-deploys/#update-an-app-made-before-this-release",
    );
    await expect(
      github.getByRole("link", {
        name: "Review the permissions of ada on GitHub",
      }),
    ).toHaveAttribute("href", installations[1]!.html_url);
    await expect(
      github.getByRole("link", { name: /Review the permissions of acme-inc/ }),
    ).toHaveCount(0);
    await axe(page);
  });

  test("no notice when every installation has the pull requests permission", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage(installations),
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(
      github.getByRole("table", { name: "Installations of the GitHub App" }),
    ).toBeVisible();
    await expect(
      github.getByText("Pull request previews need a new permission"),
    ).toHaveCount(0);
  });

  test("Check deliveries lists them and says GitHub reached the instance", async ({
    page,
    api,
  }) => {
    const answer: GitHubDeliveries = {
      data: [
        {
          delivered_at: "2026-12-12T09:00:00.000000Z",
          event: "push",
          status_code: 202,
          status: "OK",
        },
        {
          delivered_at: "2026-12-11T09:00:00.000000Z",
          event: "ping",
          status_code: 502,
          status: "Bad Gateway",
        },
      ],
      reachable: true,
      last_delivery_at: "2026-12-12T09:00:00.000000Z",
    };
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage([]),
    });
    api.set("GET /v1/github/app/deliveries", { status: 200, body: answer });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(github.getByText("None yet")).toBeVisible();
    await github.getByRole("button", { name: "Check deliveries" }).click();
    await expect(
      github.getByRole("status").filter({
        hasText: "GitHub reached this instance.",
      }),
    ).toBeVisible();
    const table = github.getByRole("table", {
      name: "The GitHub App's newest webhook deliveries",
    });
    await expect(table.getByRole("row")).toHaveCount(3);
    await expect(table.getByText("202 OK")).toBeVisible();
    await expect(table.getByText("502 Bad Gateway")).toBeVisible();
    await expect(github.getByText("None yet")).toHaveCount(0);
    await expect(
      github.getByText("GitHub's deliveries do not reach this instance."),
    ).toHaveCount(0);
    await axe(page);
  });

  test("Check deliveries shows the CI notice when none reached the instance", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage([]),
    });
    api.set("GET /v1/github/app/deliveries", {
      status: 200,
      body: {
        data: [
          {
            delivered_at: "2026-12-12T09:00:00.000000Z",
            event: "ping",
            status_code: 0,
            status: "timed out",
          },
        ],
        reachable: false,
        last_delivery_at: null,
      } satisfies GitHubDeliveries,
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await github.getByRole("button", { name: "Check deliveries" }).click();
    await expect(
      github.getByText("GitHub's deliveries do not reach this instance."),
    ).toBeVisible();
    await expect(
      github.getByRole("link", { name: "How to deploy from CI" }),
    ).toBeVisible();
    await expect(github.getByText("Not delivered: timed out")).toBeVisible();
    await axe(page);
  });

  test("a failed deliveries check shows the problem", async ({ page, api }) => {
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage([]),
    });
    api.set(
      "GET /v1/github/app/deliveries",
      problem(502, "github.unavailable", "GitHub did not answer as expected.", {
        hint: "Try again shortly.",
      }),
    );
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await github.getByRole("button", { name: "Check deliveries" }).click();
    await expect(
      github.getByRole("alert").filter({
        hasText: "GitHub did not answer as expected.",
      }),
    ).toContainText("Try again shortly.");
  });

  test("Remove asks for the App's name, then links GitHub's settings to delete it there", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage(installations),
    });
    api.set("DELETE /v1/github/app", { status: 204 });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await github.getByRole("button", { name: "Remove", exact: true }).click();
    const dialog = page.getByRole("dialog", { name: "Remove Orvano acme?" });
    await expect(dialog).toBeVisible();
    const confirm = dialog.getByRole("button", { name: "Remove App" });
    await expect(confirm).toBeDisabled();
    await dialog.getByLabel("Type Orvano acme to confirm").fill("Orvano");
    await expect(confirm).toBeDisabled();
    await dialog.getByLabel("Type Orvano acme to confirm").fill("Orvano acme");
    await axe(page);
    api.set("GET /v1/github/app", { status: 200, body: noGitHubApp });
    await confirm.click();

    await expect(dialog).toBeHidden();
    expect(api.sent("DELETE /v1/github/app")).toHaveLength(1);
    const note = github.getByRole("status").filter({
      hasText: "Orvano acme is removed from Orvano.",
    });
    await expect(note).toBeVisible();
    await expect(note).toBeFocused();
    await expect(
      note.getByRole("link", {
        name: "Delete it in the App's settings on GitHub",
      }),
    ).toHaveAttribute("href", withApp.app!.settings_url);
    await expect(
      github.getByRole("button", { name: "Create GitHub App" }),
    ).toBeVisible();
    await axe(page);
  });

  test("a developer sees the App read only and no email settings", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    api.set("GET /v1/github/app", { status: 200, body: withApp });
    api.set("GET /v1/github/installations", {
      status: 200,
      body: listPage(installations),
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(
      github.getByRole("link", { name: "Orvano acme" }),
    ).toBeVisible();
    await expect(
      github.getByRole("cell", { name: "acme-inc (organization)" }),
    ).toBeVisible();
    await expect(
      github.getByRole("button", { name: "Check deliveries" }),
    ).toHaveCount(0);
    await expect(
      github.getByRole("button", { name: "Remove", exact: true }),
    ).toHaveCount(0);
    expect(api.sent("GET /v1/email/smtp")).toHaveLength(0);
    expect(api.sent("GET /v1/github/app/deliveries")).toHaveLength(0);
    await axe(page);
  });

  test("a viewer with no App sees no create form", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.goto(settingsPath);
    await hydrated(page);
    const github = section(page);
    await expect(
      github.getByText(
        "No GitHub App is set up yet. An admin creates it here.",
      ),
    ).toBeVisible();
    await expect(github.getByText(noGitHubApp.webhook_url)).toBeVisible();
    await expect(
      github.getByRole("button", { name: "Create GitHub App" }),
    ).toHaveCount(0);
    await expect(github.getByRole("radio")).toHaveCount(0);
  });

  test("axe finds no violations on the create form in dark mode", async ({
    page,
  }) => {
    await page.emulateMedia({ colorScheme: "dark" });
    await page.goto(settingsPath);
    await hydrated(page);
    await section(page)
      .getByRole("radio", { name: "A GitHub organization" })
      .check();
    await section(page)
      .getByRole("button", { name: "Create GitHub App" })
      .click();
    await expect(
      section(page).getByText("Enter the organization's name on GitHub."),
    ).toBeVisible();
    await axe(page);
  });
});
