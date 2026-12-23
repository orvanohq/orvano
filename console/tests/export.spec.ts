import { readFileSync } from "node:fs";

import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";

import {
  type ApiMock,
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

/** Settings, Export (spec 0098, AC-2 to AC-7). The builder itself is `config-export.spec.ts`'s. */
const exportPage = projectPath("/project/settings/export/");
const folder = `${import.meta.dirname}/../../tools/fixtures/config/export`;
const expected = readFileSync(`${folder}/expected.json`, "utf8");
const fixture = JSON.parse(
  readFileSync(`${folder}/answers.json`, "utf8"),
) as Record<string, Record<string, unknown>[]>;

const ok = (body: unknown) => ({ status: 200, body });

/** The project of the shared fixture, behind the API. */
function answerFixture(api: ApiMock) {
  api.set("GET /v1/auth/sign_in_methods", ok(fixture["sign_in_methods"]));
  api.set("GET /v1/auth/security_settings", ok(fixture["security"]));
  for (const [path, part] of [
    ["/v1/oauth_providers", "oauth_providers"],
    ["/v1/platforms", "platforms"],
    ["/v1/storage/buckets", "buckets"],
    ["/v1/db/databases", "databases"],
    ["/v1/realtime/room_rules", "rooms"],
    ["/v1/email/topics", "topics"],
    ["/v1/secrets", "secrets"],
    ["/v1/webhooks", "webhooks"],
  ] as const) {
    api.set(`GET ${path}`, ok(listPage(fixture[part]!)));
  }
  api.set(
    "GET /v1/email/templates",
    ok(listPage(fixture["templates"]!.map(({ key, name }) => ({ key, name })))),
  );
  for (const template of fixture["templates"]!) {
    api.set(`GET /v1/email/templates/${String(template["key"])}`, ok(template));
  }
  api.set(
    "GET /v1/functions",
    ok(
      listPage(
        fixture["functions"]!.map((fn) => ({ ...fn, triggers: undefined })),
      ),
    ),
  );
  for (const fn of fixture["functions"]!) {
    api.set(
      `GET /v1/functions/${String(fn["name"])}/triggers`,
      ok({ data: fn["triggers"] }),
    );
  }
}

const exportButton = (page: Page) =>
  page.getByRole("button", { name: "Export orvano.json" });

/** Runs the export with `start` and gives the downloaded file. */
async function download(page: Page, start: () => Promise<unknown>) {
  const waiting = page.waitForEvent("download");
  await start();
  const file = await waiting;
  expect(file.suggestedFilename()).toBe("orvano.json");
  return readFileSync(await file.path());
}

test("downloads the bytes orvano pull writes and says what to do next", async ({
  page,
  api,
}) => {
  answerFixture(api);
  await page.goto(exportPage);
  await hydrated(page);
  const bytes = await download(page, () => exportButton(page).click());
  expect(bytes.equals(Buffer.from(expected, "utf8"))).toBe(true);

  const done = page.getByRole("status").filter({ hasText: "Downloaded" });
  await expect(done).toContainText("Downloaded orvano.json.");
  await expect(done).toContainText(
    "APPLE_PRIVATE_KEY, GOOGLE_CLIENT_SECRET, WEBHOOK_URL_1",
  );
  await expect(done).toContainText("Function code is not in the file.");
  await expect(done).toContainText("orvano db pull");
  await expect(done).toContainText("Webhook addresses are written in full.");
  await expect(exportButton(page)).toBeEnabled();
});

test("a project with nothing in it lists only the migrations note", async ({
  page,
  api,
}) => {
  await page.goto(exportPage);
  await hydrated(page);
  await download(page, () => exportButton(page).click());
  await expect(page.locator("main").getByRole("listitem")).toHaveText([
    /^Tables come from your migrations/,
  ]);
  expect(api.requests.every((r) => r.method === "GET")).toBe(true);
});

test("walks every page of a list", async ({ page, api }) => {
  const buckets = Array.from({ length: 101 }, (_, i) => ({
    ...fixture["buckets"]![0]!,
    name: `b${String(i).padStart(3, "0")}`,
  }));
  api.set(
    "GET /v1/storage/buckets",
    ok({ data: buckets.slice(0, 100), next_cursor: "next" }),
    ok(listPage(buckets.slice(100))),
  );
  await page.goto(exportPage);
  await hydrated(page);
  const bytes = await download(page, () => exportButton(page).click());
  const document = JSON.parse(bytes.toString("utf8")) as {
    storage: { buckets: object };
  };
  expect(Object.keys(document.storage.buckets)).toHaveLength(101);
  const sent = api.requests.filter((r) => r.path === "/v1/storage/buckets");
  expect(sent.map((r) => r.search)).toEqual([
    "?limit=100",
    "?limit=100&cursor=next",
  ]);
});

test("a failed read downloads nothing, and Try again reads everything again", async ({
  page,
  api,
}) => {
  answerFixture(api);
  const secrets = ok(listPage(fixture["secrets"]!));
  api.set(
    "GET /v1/secrets",
    problem(500, "internal", "The secrets could not be read.", {
      hint: "Try again in a moment.",
    }),
    secrets,
  );
  let downloads = 0;
  page.on("download", () => downloads++);
  await page.goto(exportPage);
  await hydrated(page);
  await exportButton(page).click();
  const alert = page.getByRole("alert").filter({ hasText: "secrets" });
  await expect(alert).toContainText("Try again in a moment.");
  expect(downloads).toBe(0);
  await expect(page.getByText("Downloaded orvano.json.")).toHaveCount(0);

  const bytes = await download(page, () =>
    alert.getByRole("button", { name: "Try again" }).press("Enter"),
  );
  expect(bytes.toString("utf8")).toBe(expected);
  await expect(alert).toHaveCount(0);
  await expect(exportButton(page)).toBeFocused();
});

test("waits out a 429 that says when to come back", async ({ page, api }) => {
  answerFixture(api);
  api.set(
    "GET /v1/webhooks",
    problem(
      429,
      "rate_limit.exceeded",
      "Too many requests.",
      {},
      { "Retry-After": "1" },
    ),
    ok(listPage(fixture["webhooks"]!)),
  );
  await page.goto(exportPage);
  await hydrated(page);
  const bytes = await download(page, () => exportButton(page).click());
  expect(bytes.toString("utf8")).toBe(expected);
});

test("another project drops the running export and its result", async ({
  page,
  api,
}) => {
  answerFixture(api);
  const other = {
    ...sampleProject,
    id: "prj_01jf8k2m4q0000000000000009",
    name: "Second",
  };
  api.set("GET /v1/projects", ok(listPage([sampleProject, other])));
  api.set(`GET /v1/projects/${other.id}`, ok(other));
  /** Moves inside the page, as the project switcher does. */
  const move = async (to: string) => {
    await page.evaluate((id) => {
      const url = new URL(window.location.href);
      url.searchParams.set("project", id);
      window.history.pushState(window.history.state, "", url);
      window.dispatchEvent(new PopStateEvent("popstate"));
    }, to);
    await expect(
      page.getByRole("button", { name: /switch project/ }),
    ).toContainText(to === other.id ? "Second" : sampleProject.name);
  };
  let downloads = 0;
  page.on("download", () => downloads++);
  await page.goto(exportPage);
  await hydrated(page);
  await download(page, () => exportButton(page).click());
  const said = page.getByText("Downloaded orvano.json.");
  await expect(said.first()).toBeVisible();
  await move(other.id);
  await expect(page.locator("main").getByText("Downloaded")).toHaveCount(0);

  let release = () => {};
  const held = new Promise<void>((resolve) => (release = resolve));
  await page.route("**/v1/webhooks?*", async (route) => {
    await held;
    await route.fallback();
  });
  const before = downloads;
  await exportButton(page).click();
  await expect(page.getByRole("button", { name: "Exporting…" })).toBeVisible();
  await move(sampleProject.id);
  await expect(exportButton(page)).toBeVisible();
  release();
  await page.waitForTimeout(500);
  expect(downloads).toBe(before);
  await expect(page.locator("main").getByText("Downloaded")).toHaveCount(0);
});

test("a second page of buckets that fails downloads nothing until Try again", async ({
  page,
  api,
}) => {
  const first = ok({ data: fixture["buckets"], next_cursor: "next" });
  api.set(
    "GET /v1/storage/buckets",
    first,
    problem(503, "internal.unavailable", "The buckets did not answer."),
    first,
    ok(listPage([])),
  );
  let downloads = 0;
  page.on("download", () => downloads++);
  await page.goto(exportPage);
  await hydrated(page);
  await exportButton(page).click();
  const alert = page.getByRole("alert").filter({ hasText: "buckets" });
  await expect(alert).toBeVisible();
  expect(downloads).toBe(0);
  await download(page, () =>
    alert.getByRole("button", { name: "Try again" }).click(),
  );
});

for (const scheme of ["light", "dark"] as const) {
  test(`a viewer exports, and axe finds nothing in ${scheme}`, async ({
    page,
    api,
  }) => {
    answerFixture(api);
    api.set("GET /v1/account/session", ok({ ...signedIn, role: "viewer" }));
    await page.emulateMedia({ colorScheme: scheme });
    await page.goto(exportPage);
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Settings" })
      .getByRole("link", { name: "Export" })
      .click();
    await download(page, () => exportButton(page).click());
    await expect(page.getByText("Downloaded orvano.json.")).toBeVisible();
    const found = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
      .analyze();
    expect(found.violations.map((v) => v.id)).toEqual([]);
  });
}
