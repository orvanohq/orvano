import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const settings = projectPath("/project/settings/");
const projectUrl = `GET /v1/projects/${sampleProject.id}`;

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

test.describe("project settings, general", () => {
  test("shows the name, the ID with a copy button and the created date", async ({
    page,
  }) => {
    await page.goto(settings);
    const general = page.getByRole("region", { name: "General" });
    await expect(general.getByLabel("Name")).toHaveValue("recipes-prod");
    await expect(general.getByText(sampleProject.id)).toBeVisible();
    await expect(
      general.getByRole("button", { name: "Copy project ID" }),
    ).toBeVisible();
    await expect(general.getByText("Dec 1, 2026")).toBeVisible();
  });

  test("a rename saves, and the top bar follows", async ({ page, api }) => {
    const renamed = { ...sampleProject, name: "recipes-live" };
    api.set(`PATCH /v1/projects/${sampleProject.id}`, {
      status: 200,
      body: renamed,
    });
    await page.goto(settings);
    await hydrated(page);
    const general = page.getByRole("region", { name: "General" });
    await general.getByLabel("Name").fill("recipes-live");
    await general.getByRole("button", { name: "Save" }).click();

    await expect(general.getByText("Saved.")).toBeVisible();
    await expect(
      page.getByRole("banner").getByText("recipes-live"),
    ).toBeVisible();
    expect(api.sent(`PATCH /v1/projects/${sampleProject.id}`)[0].body).toEqual({
      name: "recipes-live",
    });
  });

  test("a taken name shows on the field", async ({ page, api }) => {
    api.set(
      `PATCH /v1/projects/${sampleProject.id}`,
      problem(409, "project.name_taken", "Taken."),
    );
    await page.goto(settings);
    await hydrated(page);
    const general = page.getByRole("region", { name: "General" });
    await general.getByLabel("Name").fill("recipes-dev");
    await general.getByRole("button", { name: "Save" }).click();
    await expect(
      general.getByText(
        "A project already has this name. Names are compared ignoring case.",
      ),
    ).toBeVisible();
  });

  test("a viewer reads the name as text and sees no Save and no Delete project", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.goto(settings);
    const general = page.getByRole("region", { name: "General" });
    await expect(general.getByText("recipes-prod")).toBeVisible();
    await expect(general.getByRole("textbox")).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
    await expect(
      page.getByRole("region", { name: "Delete project" }),
    ).toHaveCount(0);
  });

  test("a developer may rename but sees no Delete project", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    await page.goto(settings);
    await expect(
      page.getByRole("region", { name: "General" }).getByLabel("Name"),
    ).toBeVisible();
    await expect(
      page.getByRole("region", { name: "Delete project" }),
    ).toHaveCount(0);
  });
});

test.describe("project settings, delete", () => {
  test("the delete button enables only for the exact name, then lands on Projects without the card", async ({
    page,
    api,
  }) => {
    api.set(`DELETE /v1/projects/${sampleProject.id}`, { status: 204 });
    await page.goto(settings);
    await hydrated(page);
    await page
      .getByRole("region", { name: "Delete project" })
      .getByRole("button", { name: "Delete project" })
      .click();
    const dialog = page.getByRole("dialog", { name: "Delete recipes-prod?" });
    const confirm = dialog.getByRole("button", { name: "Delete project" });
    await expect(confirm).toBeDisabled();
    await dialog.getByRole("textbox").fill("Recipes-prod");
    await expect(confirm).toBeDisabled();
    await dialog.getByRole("textbox").fill("recipes-prod");
    await expect(confirm).toBeEnabled();

    api.set("GET /v1/projects", { status: 200, body: listPage([]) });
    await confirm.click();
    await expect(page).toHaveURL(/\/console\/$/);
    await expect(
      page.getByRole("heading", { level: 2, name: "No projects yet." }),
    ).toBeVisible();
    expect(api.sent(`DELETE /v1/projects/${sampleProject.id}`)).toHaveLength(1);
  });

  test("a busy project says so and keeps the dialog open", async ({
    page,
    api,
  }) => {
    api.set(
      `DELETE /v1/projects/${sampleProject.id}`,
      problem(409, "project.busy", "Busy."),
    );
    await page.goto(settings);
    await hydrated(page);
    await page
      .getByRole("region", { name: "Delete project" })
      .getByRole("button", { name: "Delete project" })
      .click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("textbox").fill("recipes-prod");
    await dialog.getByRole("button", { name: "Delete project" }).click();
    await expect(
      dialog.getByText(
        "This project is in use right now. Try again in a moment.",
      ),
    ).toBeVisible();
  });
});

test.describe("project pages", () => {
  test("a project that does not exist sends you to Projects", async ({
    page,
    api,
  }) => {
    api.set(projectUrl, problem(404, "project.not_found", "No project."));
    await page.goto(settings);
    await expect(page).toHaveURL(/\/console\/$/);
  });

  test("a project that fails to load shows the error block", async ({
    page,
    api,
  }) => {
    api.set(projectUrl, problem(503, "service.unavailable", "Down."));
    await page.goto(settings);
    await expect(
      page.getByRole("alert").filter({ hasText: "Down." }),
    ).toBeVisible();
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds nothing on Settings and its delete dialog in ${colorScheme}`, async ({
    page,
  }) => {
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(settings);
    await hydrated(page);
    await axe(page);
    await page
      .getByRole("region", { name: "Delete project" })
      .getByRole("button", { name: "Delete project" })
      .click();
    await expect(page.getByRole("dialog")).toBeVisible();
    await axe(page);
  });
}
