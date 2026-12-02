import AxeBuilder from "@axe-core/playwright";

import {
  adminMember,
  expect,
  page as listPage,
  problem,
  test,
} from "./fixtures";
import { hydrated, path } from "./helpers";

const grace = {
  ...adminMember,
  id: "mem_01jf8k2m4q0000000000000001",
  account_id: "acc_01jf8k2m4q0000000000000001",
  email: "grace@example.com",
  name: "Grace Hopper",
  role: "viewer" as const,
  last_seen_at: null,
};

test.describe("members page", () => {
  test("lists every member with the role, the join date and the last activity", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/members", {
      status: 200,
      body: listPage([adminMember, grace]),
    });
    await page.goto(path("/members/"));
    await hydrated(page);

    const table = page.getByRole("table", { name: "Members of this instance" });
    const ada = table.getByRole("row", { name: /Ada Lovelace/ });
    await expect(ada.getByText("You")).toBeVisible();
    await expect(ada.getByText("Admin")).toBeVisible();
    await expect(ada.getByText("Dec 1, 2026")).toBeVisible();
    const viewer = table.getByRole("row", { name: /Grace Hopper/ });
    await expect(viewer.getByText("Viewer")).toBeVisible();
    await expect(viewer.getByText("Never")).toBeVisible();
    await expect(viewer.getByText("You")).toHaveCount(0);
  });

  test("loads the next page on Load more", async ({ page, api }) => {
    api.set("GET /v1/members", {
      status: 200,
      body: listPage([adminMember], "next-cursor"),
    });
    await page.goto(path("/members/"));
    await hydrated(page);
    api.set("GET /v1/members", { status: 200, body: listPage([grace]) });

    await page.getByRole("button", { name: "Load more" }).click();

    await expect(page.getByRole("row", { name: /Grace Hopper/ })).toBeVisible();
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    expect(api.requests.some((r) => r.path === "/v1/members")).toBe(true);
  });

  test("a failed list shows the problem and retries", async ({ page, api }) => {
    api.set(
      "GET /v1/members",
      problem(503, "service.unavailable", "The database is not ready.", {
        hint: "Try again in a few seconds.",
      }),
      { status: 200, body: listPage([adminMember]) },
    );
    await page.goto(path("/members/"));
    await hydrated(page);

    const alert = page.getByRole("alert").filter({ hasText: "not ready" });
    await expect(alert).toContainText("The database is not ready.");
    await expect(alert).toContainText("Try again in a few seconds.");
    await alert.getByRole("button", { name: "Try again" }).click();
    await expect(page.getByRole("row", { name: /Ada Lovelace/ })).toBeVisible();
  });

  test("has no axe violations", async ({ page }) => {
    await page.goto(path("/members/"));
    await hydrated(page);
    await expect(page.getByRole("row", { name: /Ada Lovelace/ })).toBeVisible();
    const results = await new AxeBuilder({ page }).analyze();
    expect(results.violations).toEqual([]);
  });
});
