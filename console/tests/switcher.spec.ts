import type { Project } from "@orvano/management";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  sampleSchema,
  signedIn,
  test,
  type ApiMock,
} from "./fixtures";
import { hydrated, projectId, projectPath } from "./helpers";

const staging: Project = {
  ...sampleProject,
  id: "prj_01jf8k2m4q00000000000000st",
  name: "recipes-staging",
};

function twoProjects(api: ApiMock) {
  api.set("GET /v1/projects", {
    status: 200,
    body: listPage([sampleProject, staging]),
  });
  api.set(`GET /v1/projects/${staging.id}`, { status: 200, body: staging });
  api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
}

const switcher = (name = "recipes-prod") => ({
  name: `${name}, switch project`,
});

test("from a table's Schema tab, choosing a project opens its Databases page with only the project", async ({
  page,
  api,
}) => {
  twoProjects(api);
  await page.goto(`${projectPath("/project/database/schema/")}&table=posts`);
  await hydrated(page);
  await page.getByRole("button", switcher()).click();

  const list = page.getByRole("listbox");
  await expect(
    list.getByRole("option", { name: /recipes-prod/ }),
  ).toContainText("(current)");
  await page.getByRole("combobox", { name: "Search projects" }).fill("stag");
  await expect(list.getByRole("option", { name: /recipes-prod/ })).toHaveCount(
    0,
  );
  await page.keyboard.press("Enter");

  await expect(page).toHaveURL(
    new RegExp(`/console/project/databases/\\?project=${staging.id}$`),
  );
  // A page change: announced, and focus on the new page's heading (spec 0074, AC-20 with AC-5 and AC-6); the
  // Database area opens on its Databases page (spec 0094, AC-26).
  await expect(page.locator("#route-announcer")).toHaveText("Databases");
  await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  await expect(
    page.getByRole("button", switcher("recipes-staging")),
  ).toBeVisible();
});

test("Escape closes the switcher and returns focus to it", async ({
  page,
  api,
}) => {
  twoProjects(api);
  await page.goto(projectPath("/project/logs/"));
  await hydrated(page);
  const button = page.getByRole("button", switcher());
  await button.click();
  await expect(
    page.getByRole("combobox", { name: "Search projects" }),
  ).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(page.getByRole("listbox")).toBeHidden();
  await expect(button).toBeFocused();
});

test("a search with no match says so, and All projects opens Projects", async ({
  page,
  api,
}) => {
  twoProjects(api);
  await page.goto(projectPath("/project/logs/"));
  await hydrated(page);
  await page.getByRole("button", switcher()).click();
  await page.getByRole("combobox", { name: "Search projects" }).fill("zzz");
  await expect(page.getByText("No projects match")).toBeVisible();
  await page.getByRole("option", { name: "All projects" }).click();
  await expect(page).toHaveURL(/\/console\/$/);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Projects");
});

test("New project opens the dialog, and Cancel returns focus to the switcher", async ({
  page,
  api,
}) => {
  twoProjects(api);
  await page.goto(projectPath("/project/logs/"));
  await hydrated(page);
  const button = page.getByRole("button", switcher());
  await button.click();
  await page.getByRole("option", { name: "New project" }).click();
  const dialog = page.getByRole("dialog", { name: "New project" });
  await expect(dialog).toBeVisible();
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(dialog).toBeHidden();
  await expect(button).toBeFocused();
});

test("a viewer gets no New project", async ({ page, api }) => {
  twoProjects(api);
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role: "viewer" },
  });
  await page.goto(projectPath("/project/logs/"));
  await hydrated(page);
  await page.getByRole("button", switcher()).click();
  await expect(
    page.getByRole("option", { name: "All projects" }),
  ).toBeVisible();
  await expect(page.getByRole("option", { name: "New project" })).toHaveCount(
    0,
  );
});

test("a failed load shows Try again", async ({ page, api }) => {
  api.set(
    "GET /v1/projects",
    problem(500, "server.error", "Something went wrong."),
    { status: 200, body: listPage([sampleProject, staging]) },
  );
  await page.goto(projectPath("/project/logs/"));
  await hydrated(page);
  await page.getByRole("button", switcher()).click();
  await expect(
    page.getByText("The projects could not be loaded."),
  ).toBeVisible();
  await page.getByRole("button", { name: "Try again" }).click();
  await expect(
    page.getByRole("option", { name: "recipes-staging" }),
  ).toBeVisible();
});

test("the switcher shows on project pages only", async ({ page }) => {
  await page.goto(projectPath("/project/logs/", projectId));
  await expect(page.getByRole("button", switcher())).toBeVisible();
  await page.goto("./members/");
  await hydrated(page);
  await expect(
    page.getByRole("button", { name: /switch project/ }),
  ).toHaveCount(0);
});

test("once the list loads, the first match is highlighted, never All projects", async ({
  page,
  api,
}) => {
  twoProjects(api);
  await page.goto(projectPath("/project/logs/"));
  await hydrated(page);
  await page.getByRole("button", switcher()).click();
  await expect(
    page.getByRole("option", { name: /recipes-prod/ }),
  ).toHaveAttribute("aria-selected", "true");
  await page.getByRole("combobox", { name: "Search projects" }).fill("stag");
  await expect(
    page.getByRole("option", { name: "recipes-staging" }),
  ).toHaveAttribute("aria-selected", "true");
  await page.keyboard.press("ArrowDown");
  await expect(
    page.getByRole("option", { name: "All projects" }),
  ).toHaveAttribute("aria-selected", "true");
  await page.keyboard.press("ArrowUp");
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(
    new RegExp(`/console/project/logs/\\?project=${staging.id}$`),
  );
});
