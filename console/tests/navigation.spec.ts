import { expect, test } from "./fixtures";

import { hydrated, path, projectPath } from "./helpers";
import { answerLogs, logsPath } from "./logs";

declare global {
  interface Window {
    __orvanoMarker?: string;
  }
}

/**
 * Rail clicks are client side navigations: a marker on window survives, and no request fails. A missing or
 * misserved route data file would otherwise fall back silently to full page reloads.
 */
test("sidebar navigation stays in the app with no failed requests", async ({
  page,
}) => {
  const failures: string[] = [];
  page.on("response", (response) => {
    if (response.status() >= 400) {
      failures.push(`${response.status()} ${response.url()}`);
    }
  });

  await page.goto(projectPath("/project/auth/"));
  await hydrated(page);
  await page.evaluate(() => {
    window.__orvanoMarker = "still here";
  });

  const rail = page.getByRole("navigation", { name: "Project" });
  for (const [label, heading] of [
    // The Database area opens on its Databases page (spec 0094, AC-26).
    ["Database", "Databases"],
    ["Storage", "Storage"],
    ["Functions", "Functions"],
    ["Logs", "Logs"],
    // Settings opens its first page, General (spec 0074, AC-23).
    ["Settings", "General"],
  ] as const) {
    await rail.getByRole("link", { name: label }).click();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(heading);
    await expect(page).toHaveURL(/\?project=prj_01jf8k2m4q0000000000000000$/);
  }
  // The sidebar has no Projects item in a project (spec 0074, AC-20): the mark and the switcher lead there.
  await page.getByRole("banner").getByRole("link", { name: "Orvano" }).click();
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Projects");

  expect(await page.evaluate(() => window.__orvanoMarker)).toBe("still here");
  expect(failures).toEqual([]);
});

/** The root layout's route announcer (spec 0074, AC-5). */
const announcer = (page: import("@playwright/test").Page) =>
  page.locator("#route-announcer");

test.describe("page changes (spec 0074, AC-4 to AC-7)", () => {
  test("the title follows every move and the first page announces nothing", async ({
    page,
  }) => {
    await page.goto(path("/members/"));
    await hydrated(page);
    await expect(page).toHaveTitle("Members · Orvano");
    await expect(announcer(page)).toHaveText("");

    await page
      .getByRole("navigation", { name: "Instance" })
      .getByRole("link", { name: "Audit log" })
      .click();
    await expect(page).toHaveTitle("Audit log · Orvano");
    await expect(announcer(page)).toHaveText("Audit log");
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();

    await page.goBack();
    await expect(page).toHaveTitle("Members · Orvano");
    await expect(announcer(page)).toHaveText("Members");
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  });

  test("a move that changes only a filter keeps focus and announces nothing", async ({
    page,
    api,
  }) => {
    answerLogs(api, []);
    await page.goto(logsPath());
    await hydrated(page);
    await page.getByRole("combobox", { name: "Level" }).click();
    await page.getByRole("option", { name: "Errors only" }).click();
    await expect(page).toHaveURL(/level=error/);
    await expect(announcer(page)).toHaveText("");
    await expect(page.getByRole("heading", { level: 1 })).not.toBeFocused();
  });

  test("a page change scrolls to the top and Back restores the position", async ({
    page,
  }) => {
    await page.setViewportSize({ width: 1280, height: 400 });
    await page.goto(path("/kit/"));
    await hydrated(page);
    await page.evaluate(() => window.scrollTo(0, 600));
    await expect.poll(() => page.evaluate(() => window.scrollY)).toBe(600);

    await page.getByRole("link", { name: "Orvano", exact: true }).click();
    await expect(page).toHaveTitle("Projects · Orvano");
    expect(await page.evaluate(() => window.scrollY)).toBe(0);

    await page.goBack();
    await expect(page).toHaveTitle("Base components · Orvano");
    await expect.poll(() => page.evaluate(() => window.scrollY)).toBe(600);
  });

  test("an address without its trailing slash is replaced by the slash form", async ({
    page,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    const entries = await page.evaluate(() => history.length);
    await page.evaluate(() => {
      history.pushState(history.state, "", "/console/members");
      dispatchEvent(new PopStateEvent("popstate", { state: history.state }));
    });
    await expect(page).toHaveURL(/\/console\/members\/$/);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("Members");
    // The pushState above made the one new entry; the fix replaced it.
    expect(await page.evaluate(() => history.length)).toBe(entries + 1);
  });

  test("a page whose code is gone after an upgrade asks for a reload", async ({
    page,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    await page.route("**/console/assets/members-page-*.js", (route) =>
      route.fulfill({ status: 404, body: "" }),
    );
    await page
      .getByRole("navigation", { name: "Instance" })
      .getByRole("link", { name: "Members" })
      .click();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "The console was updated",
    );
    await expect(page.getByRole("button", { name: "Reload" })).toBeVisible();
    // A reload fixes it, so there is nothing to report.
    await expect(
      page.getByRole("link", { name: "Report a problem" }),
    ).toHaveCount(0);
  });

  test("a page that crashes offers a way to report it, with no error text in the link (spec 0102, AC-2)", async ({
    page,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    // Any module that throws while it loads ends at the same error page.
    await page.route("**/console/assets/members-page-*.js", (route) =>
      route.fulfill({
        contentType: "text/javascript",
        body: 'throw new Error("secret detail");',
      }),
    );
    await page
      .getByRole("navigation", { name: "Instance" })
      .getByRole("link", { name: "Members" })
      .click();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Something went wrong",
    );
    const link = page.getByRole("link", { name: "Report a problem" });
    await expect(link).toHaveAttribute(
      "href",
      "https://github.com/orvanohq/orvano/issues/new/choose",
    );
    await expect(link).toHaveAttribute("rel", "noreferrer");
  });
});
