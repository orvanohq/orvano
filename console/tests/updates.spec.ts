import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import {
  expect,
  problem,
  signedIn,
  test,
  updateAvailable,
  upToDate,
} from "./fixtures";
import { hydrated, path } from "./helpers";

const settingsPath = path("/settings/");
const dismissedKey = "orvano.update-notice.dismissed";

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
  return page.getByRole("region", { name: "Updates" });
}

test.describe("updates in instance settings (spec 0095, AC-4)", () => {
  test("an available update shows the version, the notes and both commands, and passes axe", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/updates/status", {
      status: 200,
      body: updateAvailable("0.5.0"),
    });
    await page.goto(settingsPath + "#updates");
    const updates = section(page);
    await expect(updates.getByText("This server runs Orvano")).toContainText(
      "0.4.1",
    );
    await expect(
      updates.getByText(/Orvano\s+0\.5\.0\s+is available/),
    ).toBeVisible();
    await expect(
      updates.getByRole("link", { name: /Read the release notes/ }),
    ).toHaveAttribute(
      "href",
      "https://github.com/orvanohq/orvano/releases/tag/v0.5.0",
    );
    await expect(
      updates.getByLabel("Command that updates the CLI", { exact: true }),
    ).toContainText(
      "curl -fsSL https://get.orvano.dev | sudo sh -s -- --version 0.5.0 --no-init",
    );
    await expect(
      updates.getByLabel("Upgrade command", { exact: true }),
    ).toContainText("sudo orvano server upgrade");
    expect(api.sent("GET /v1/updates/status")[0].search).toBe("?max_age=3600");
    await axe(page);
  });

  test("up to date, then Check now asks for a fresh check and says the answer", async ({
    page,
    api,
  }) => {
    await page.goto(settingsPath);
    const updates = section(page);
    await expect(updates.getByText(/It is up to date/)).toBeVisible();
    await hydrated(page);

    api.set("GET /v1/updates/status", {
      status: 200,
      body: updateAvailable("0.4.2"),
    });
    await updates.getByRole("button", { name: "Check now" }).click();
    await expect(
      page
        .getByRole("status")
        .filter({ hasText: "Orvano 0.4.2 is available." }),
    ).toHaveCount(1);
    await expect(
      updates.getByLabel("Upgrade command", { exact: true }),
    ).toBeVisible();
    expect(
      api.sent("GET /v1/updates/status").map((request) => request.search),
    ).toEqual(["?max_age=3600", "?max_age=0"]);
  });

  test("with checks off it names the setting and links the releases, with no Check now", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/updates/status", {
      status: 200,
      body: {
        ...upToDate,
        check: "off",
        status: "unknown",
        reason: "check_off",
        checked_at: null,
        latest: null,
      },
    });
    await page.goto(settingsPath);
    const updates = section(page);
    await expect(updates.getByText("ORVANO_UPDATE_CHECK=false")).toBeVisible();
    await expect(
      updates.getByRole("link", { name: /releases on GitHub/ }),
    ).toHaveAttribute("href", "https://github.com/orvanohq/orvano/releases");
    await expect(
      updates.getByRole("button", { name: "Check now" }),
    ).toHaveCount(0);
  });

  test("a failed check and a failed read each say so", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/updates/status", {
      status: 200,
      body: {
        ...upToDate,
        status: "unknown",
        reason: "check_failed",
        checked_at: null,
        last_error: "rate_limited",
        latest: null,
      },
    });
    await page.goto(settingsPath);
    const updates = section(page);
    await expect(
      updates.getByText(/could not check for updates yet/),
    ).toBeVisible();
    await expect(
      updates.getByText(/GitHub limited the last check/),
    ).toBeVisible();

    api.set(
      "GET /v1/updates/status",
      problem(500, "internal.error", "Something failed.", {
        hint: "Try again.",
      }),
    );
    await page.reload();
    await expect(
      section(page).getByRole("button", { name: /Try again|Retry/ }),
    ).toBeVisible();
  });
});

test.describe("the update notice on Projects (spec 0095, AC-5)", () => {
  test("an admin sees it, follows it to the section, and a dismissal holds until a newer version", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/updates/status", {
      status: 200,
      body: updateAvailable("0.5.0"),
    });
    await page.goto(path("/"));
    const text = "Orvano 0.5.0 is available. You run 0.4.1.";
    await expect(
      page.getByRole("status").filter({ hasText: text }),
    ).toHaveCount(1);
    await expect(
      page.getByRole("link", { name: "See how to upgrade" }),
    ).toHaveAttribute("href", "/console/settings/#updates");
    await axe(page);

    await page
      .getByRole("button", { name: "Dismiss the notice for Orvano 0.5.0" })
      .click();
    await expect(page.getByText(text, { exact: true })).toHaveCount(0);
    expect(
      await page.evaluate((key) => localStorage.getItem(key), dismissedKey),
    ).toBe("0.5.0");

    await page.reload();
    await hydrated(page);
    await expect(page.getByText(text, { exact: true })).toHaveCount(0);

    api.set("GET /v1/updates/status", {
      status: 200,
      body: updateAvailable("0.5.1"),
    });
    await page.reload();
    await expect(
      page
        .getByText("Orvano 0.5.1 is available. You run 0.4.1.", { exact: true })
        .last(),
    ).toBeVisible();
  });

  test("nothing shows when up to date or the read fails, and a developer makes no call", async ({
    page,
    api,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    await expect(page.getByText(/is available\. You run/)).toHaveCount(0);

    api.set(
      "GET /v1/updates/status",
      problem(500, "internal.error", "Something failed.", {
        hint: "Try again.",
      }),
    );
    await page.reload();
    await hydrated(page);
    await expect(page.getByText(/is available\. You run/)).toHaveCount(0);

    const before = api.sent("GET /v1/updates/status").length;
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    await page.reload();
    await expect(
      page.getByRole("heading", { level: 1, name: "Projects" }),
    ).toBeVisible();
    await hydrated(page);
    expect(api.sent("GET /v1/updates/status")).toHaveLength(before);
  });
});
