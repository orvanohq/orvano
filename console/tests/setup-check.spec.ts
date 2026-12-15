import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import {
  allPassedChecks,
  expect,
  page as listPage,
  problem,
  savedSmtpSettings,
  setupCheck,
  setupReport,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, path } from "./helpers";
import { item, openPalette, palette } from "./palette";

const checkPath = path("/setup-check/");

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

/** A fresh install: three required checks need attention, SMTP is set but fails, GitHub is optional. */
const attention = setupReport([
  setupCheck(
    "domain",
    "passed",
    "reaches_this_server",
    "orvano.example.com resolves to this server.",
  ),
  setupCheck(
    "https",
    "passed",
    "trusted",
    "Let's Encrypt certificate, valid until 13 February 2027. Caddy renews it on its own.",
  ),
  setupCheck(
    "function_runner",
    "attention",
    "docker_unreachable",
    "orvano-executor cannot reach Docker through the socket proxy.",
  ),
  setupCheck(
    "database",
    "passed",
    "backup_ok",
    "PostgreSQL 17.2 connected. Nightly backup at 02:00 UTC to /opt/orvano/backups, kept 7 days. Last backup 5 hours ago.",
  ),
  setupCheck(
    "admin",
    "passed",
    "admins_present",
    "ada@example.com is the instance admin.",
  ),
  setupCheck(
    "smtp",
    "attention",
    "auth_failed",
    "535 5.7.8 Authentication credentials invalid",
  ),
  setupCheck(
    "sites_dns",
    "attention",
    "no_wildcard",
    "*.sites.example.com has no record. Add the records below.",
    {
      records: [
        { name: "*.sites.example.com", type: "A", value: "203.0.113.24" },
      ],
    },
  ),
  setupCheck(
    "github",
    "optional",
    "not_connected",
    "No GitHub App yet. Create one to deploy functions and sites on push.",
  ),
]);

function row(page: Page, title: string) {
  return page
    .getByRole("list", { name: "Setup checks" })
    .getByRole("listitem")
    .filter({ has: page.getByRole("heading", { name: title, exact: true }) });
}

test.describe("setup check", () => {
  test("the page draws every check with its badge, records and fixes, and passes axe", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/setup/checks", { status: 200, body: attention });
    await page.goto(checkPath);
    await expect(page).toHaveTitle("Setup check · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Finish setting up Orvano",
    );
    await expect(
      page.getByText("4 of 7 required checks passed", { exact: true }),
    ).toBeVisible();
    const bar = page.getByRole("progressbar", {
      name: "Required checks passed",
    });
    await expect(bar).toHaveAttribute("aria-valuenow", "4");
    await expect(bar).toHaveAttribute("aria-valuemax", "7");

    const list = page.getByRole("list", { name: "Setup checks" });
    await expect(list.getByRole("listitem")).toHaveCount(8);
    await expect(row(page, "Domain").getByText("Passed")).toBeVisible();
    await expect(
      row(page, "Function runner").getByText("Needs attention"),
    ).toBeVisible();
    await expect(
      row(page, "GitHub deploys").getByText("Optional"),
    ).toBeVisible();

    // A passed row has no fix; an attention row has its records, Check again and How to fix.
    await expect(row(page, "Domain").getByRole("button")).toHaveCount(0);
    const sites = row(page, "Wildcard DNS for sites");
    await expect(
      sites.getByRole("region", { name: "Wildcard DNS for sites DNS records" }),
    ).toContainText("*.sites.example.com   A   203.0.113.24");
    await expect(
      sites.getByRole("button", {
        name: "Copy wildcard dns for sites dns records",
      }),
    ).toBeVisible();
    await expect(
      sites.getByRole("button", {
        name: "Check again (Wildcard DNS for sites)",
      }),
    ).toBeVisible();
    await expect(
      sites.getByRole("link", { name: /How to fix/ }),
    ).toHaveAttribute(
      "href",
      "https://orvano.dev/docs/start/setup-check/#sites-dns",
    );
    await expect(
      row(page, "Email (SMTP)").getByRole("button", {
        name: "Send test email",
      }),
    ).toBeVisible();
    await expect(
      row(page, "Email (SMTP)").getByRole("link", { name: "Edit SMTP" }),
    ).toHaveAttribute("href", "/console/settings/#email");
    await expect(
      row(page, "GitHub deploys").getByRole("link", { name: "Connect GitHub" }),
    ).toHaveAttribute("href", "/console/settings/#github");
    await expect(
      page.getByText(
        "You can skip optional checks and come back from Instance settings.",
      ),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "Go to projects" }),
    ).toBeVisible();

    expect(api.sent("GET /v1/setup/checks")[0].search).toBe("?max_age=15");
    await axe(page);
  });

  test("the rows say Checking while the first run goes, and that state passes axe", async ({
    page,
    api,
  }) => {
    let release: () => void = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    await page.route("**/v1/setup/checks**", async (route) => {
      await held;
      await route.fulfill({
        status: 200,
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(allPassedChecks),
      });
    });
    await page.goto(checkPath);
    const list = page.getByRole("list", { name: "Setup checks" });
    await expect(list).toHaveAttribute("aria-busy", "true");
    await expect(list.getByText("Checking…")).toHaveCount(8);
    await axe(page);
    release();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Your server is set up",
    );
    await expect(list).toHaveAttribute("aria-busy", "false");
    void api;
  });

  test("all passed says so, offers Create first project with no project, and passes axe", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/projects", { status: 200, body: listPage([]) });
    await page.goto(checkPath);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Your server is set up",
    );
    await expect(
      page.getByText("7 of 7 required checks passed", { exact: true }),
    ).toBeVisible();
    await expect(
      page.getByRole("status").filter({ hasText: "Checks finished: 7 of 7" }),
    ).toHaveCount(1);
    await page.getByRole("button", { name: "Create first project" }).click();
    await expect(page.getByRole("dialog")).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(page.getByRole("dialog")).toBeHidden();
    await axe(page);
  });

  test("Check again asks for a fresh run and keeps the old rows until it lands", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/setup/checks", { status: 200, body: attention });
    api.set("GET /v1/setup/checks?max_age=0", {
      status: 200,
      body: allPassedChecks,
    });
    await page.goto(checkPath);
    await hydrated(page);
    await expect(
      page.getByText("4 of 7 required checks passed", { exact: true }),
    ).toBeVisible();
    await page
      .getByRole("button", { name: "Check again", exact: true })
      .click();
    await expect(
      page.getByText("7 of 7 required checks passed", { exact: true }),
    ).toBeVisible();
    expect(
      api.sent("GET /v1/setup/checks").map((request) => request.search),
    ).toEqual(["?max_age=15", "?max_age=0"]);
  });

  test("Check again is announced even when the server answers the same run", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/setup/checks", { status: 200, body: attention });
    await page.goto(checkPath);
    await hydrated(page);
    await expect(
      page.getByRole("status").filter({ hasText: "Checks finished: 4 of 7" }),
    ).toHaveCount(1);
    await page.evaluate(() => {
      const said: string[] = [];
      (window as unknown as { said: string[] }).said = said;
      const region = [...document.querySelectorAll('[role="status"]')].find(
        (node) => node.textContent?.startsWith("Checks finished") === true,
      );
      if (!region) {
        return;
      }
      new MutationObserver(() => {
        if (region.textContent) {
          said.push(region.textContent);
        }
      }).observe(region, {
        childList: true,
        characterData: true,
        subtree: true,
      });
    });
    await page
      .getByRole("button", { name: "Check again", exact: true })
      .click();
    await expect
      .poll(() =>
        page.evaluate(() => (window as unknown as { said: string[] }).said),
      )
      .toEqual(["Checks finished: 4 of 7 required checks passed."]);
  });

  test("Send test email reports success and the server's error inline", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/setup/checks", { status: 200, body: attention });
    api.set("GET /v1/email/smtp", { status: 200, body: savedSmtpSettings });
    api.set(
      "POST /v1/email/smtp/test",
      {
        status: 200,
        body: { to: signedIn.account.email, sent_at: "2026-12-15T10:00:00Z" },
      },
      problem(
        502,
        "email.send_failed",
        "535 5.7.8 Authentication credentials invalid",
        { hint: "Check the username and password." },
      ),
    );
    await page.goto(checkPath);
    const smtp = row(page, "Email (SMTP)");
    await smtp.getByRole("button", { name: "Send test email" }).click();
    await expect(smtp.getByRole("status")).toHaveText(
      `Sent to ${signedIn.account.email}.`,
    );
    expect(api.sent("POST /v1/email/smtp/test")[0].body).toEqual({
      to: signedIn.account.email,
    });
    await smtp.getByRole("button", { name: "Send test email" }).click();
    await expect(smtp.getByRole("status")).toContainText(
      "535 5.7.8 Authentication credentials invalid",
    );
  });

  test("a failed run shows the error with Try again", async ({ page, api }) => {
    api.set(
      "GET /v1/setup/checks",
      problem(500, "internal.error", "Something failed.", {
        hint: "Try again.",
      }),
      { status: 200, body: allPassedChecks },
    );
    await page.goto(checkPath);
    await expect(page.getByRole("alert")).toContainText("Something failed.");
    await page.getByRole("button", { name: "Try again" }).click();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Your server is set up",
    );
  });

  test("a developer sees the note and no call is made", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    await page.goto(checkPath);
    await expect(
      page.getByRole("heading", {
        name: "Only admins can run the setup check.",
      }),
    ).toBeVisible();
    await page.goto(path("/"));
    await expect(
      page.getByRole("heading", { level: 1, name: "Projects" }),
    ).toBeVisible();
    await hydrated(page);
    expect(api.sent("GET /v1/setup/checks")).toHaveLength(0);
  });
});

test.describe("setup check around the console", () => {
  test("after saving SMTP the page asks for a fresh run, not the server's last one", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/setup/checks", { status: 200, body: attention });
    api.set("PATCH /v1/email/smtp", { status: 200, body: savedSmtpSettings });
    await page.goto(checkPath);
    await page.getByRole("link", { name: "Edit SMTP" }).click();
    const email = page.getByRole("region", { name: "Email", exact: true });
    await email.getByLabel("Host").fill("smtp.example.com");
    await email.getByLabel("Port").fill("587");
    await email.getByLabel("From address").fill("auth@example.com");
    await email.getByRole("button", { name: "Save" }).click();
    await expect(email.getByRole("status").first()).toHaveText("Saved.");
    await page.getByRole("link", { name: "Open setup check" }).click();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Finish setting up Orvano",
    );
    expect(
      api.sent("GET /v1/setup/checks").map((request) => request.search),
    ).toEqual(["?max_age=15", "?max_age=0"]);
  });

  test("a fresh read that fails leaves the next read fresh too", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/setup/checks", { status: 200, body: attention });
    api.set(
      "GET /v1/setup/checks?max_age=0",
      problem(500, "internal.error", "Something failed.", {
        hint: "Try again.",
      }),
      { status: 200, body: attention },
    );
    api.set("PATCH /v1/email/smtp", { status: 200, body: savedSmtpSettings });
    await page.goto(checkPath);
    await page.getByRole("link", { name: "Edit SMTP" }).click();
    const email = page.getByRole("region", { name: "Email", exact: true });
    await email.getByLabel("Host").fill("smtp.example.com");
    await email.getByLabel("Port").fill("587");
    await email.getByLabel("From address").fill("auth@example.com");
    await email.getByRole("button", { name: "Save" }).click();
    await expect(email.getByRole("status").first()).toHaveText("Saved.");
    await page.getByRole("link", { name: "Open setup check" }).click();
    await expect.poll(() => api.sent("GET /v1/setup/checks").length).toBe(2);

    // The failed fresh read did not use up the change: the Projects notice asks for a fresh run as well.
    await page.getByRole("link", { name: "Go to projects" }).click();
    await expect(
      page.getByText("3 setup checks need attention.", { exact: true }).last(),
    ).toBeVisible();
    expect(
      api.sent("GET /v1/setup/checks").map((request) => request.search),
    ).toEqual(["?max_age=15", "?max_age=0", "?max_age=0"]);
  });

  test("the Projects page tells an admin how many checks need attention", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/setup/checks", { status: 200, body: attention });
    await page.goto(path("/"));
    await expect(
      page.getByRole("status").filter({
        hasText: "3 setup checks need attention.",
      }),
    ).toHaveCount(1);
    await expect(
      page.getByText("3 setup checks need attention.", { exact: true }).last(),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "Open setup check" }),
    ).toHaveAttribute("href", "/console/setup-check/");
    expect(api.sent("GET /v1/setup/checks")[0].search).toBe("?max_age=300");
    await axe(page);
  });

  test("the Projects page shows nothing when every required check passed or the read failed", async ({
    page,
    api,
  }) => {
    await page.goto(path("/"));
    await expect(
      page.getByRole("heading", { level: 1, name: "Projects" }),
    ).toBeVisible();
    await hydrated(page);
    await expect(page.getByText(/setup checks? needs? attention/)).toHaveCount(
      0,
    );

    api.set(
      "GET /v1/setup/checks",
      problem(500, "internal.error", "Something failed.", {
        hint: "Try again.",
      }),
    );
    await page.reload();
    await hydrated(page);
    await expect(page.getByText(/setup checks? needs? attention/)).toHaveCount(
      0,
    );
  });

  test("Instance settings links the setup check for admins", async ({
    page,
  }) => {
    await page.goto(path("/settings/"));
    const section = page.getByRole("region", { name: "Setup check" });
    await expect(
      section.getByRole("link", { name: "Open setup check" }),
    ).toHaveAttribute("href", "/console/setup-check/");
  });

  test("the palette finds the page for an admin by its keywords", async ({
    page,
  }) => {
    await openPalette(page, path("/"));
    await page.keyboard.type("health");
    await expect(item(page, "setupCheck")).toHaveCount(1);
    await item(page, "setupCheck").click();
    await expect(page).toHaveTitle("Setup check · Orvano");
    await expect(palette(page)).toBeHidden();
  });
});
