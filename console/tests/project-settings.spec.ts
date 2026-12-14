import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { Platform } from "@orvano/management";

import {
  adminMember,
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const settings = projectPath("/project/settings/");
const platformsPage = projectPath("/project/settings/platforms/");
const membersPage = projectPath("/project/settings/members/");
const deletePage = projectPath("/project/settings/delete/");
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

const web: Platform = {
  id: "plt_01jf8k2m4q0000000000000000",
  project_id: sampleProject.id,
  type: "web",
  name: "Web app",
  identifier: "https://app.example.com",
  created_at: "2026-12-01T10:00:00.000000Z",
  updated_at: "2026-12-01T10:00:00.000000Z",
};

const plain: Platform = {
  ...web,
  id: "plt_01jf8k2m4q0000000000000001",
  name: "Staging",
  identifier: "http://staging.example.com",
};

test.describe("project settings, platforms", () => {
  test("lists platforms with the project header and marks an unencrypted origin", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/platforms", {
      status: 200,
      body: listPage([web, plain]),
    });
    await page.goto(platformsPage);
    const platforms = page.getByRole("region", { name: "Platforms" });
    await expect(platforms.getByRole("row")).toHaveCount(3);
    const staging = platforms.getByRole("row", { name: /Staging/ });
    await expect(staging.getByText("Not encrypted")).toBeVisible();
    await expect(
      platforms
        .getByRole("row", { name: /Web app/ })
        .getByText("Not encrypted"),
    ).toHaveCount(0);
    expect(api.sent("GET /v1/platforms")[0].headers["orvano-project"]).toBe(
      sampleProject.id,
    );
  });

  test("the empty state says what to register", async ({ page }) => {
    await page.goto(platformsPage);
    await expect(
      page.getByText(
        "No platforms yet. Register your app's address so its pages can call this project.",
      ),
    ).toBeVisible();
  });

  test("adds a platform, and the identifier hint follows the type", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/platforms", { status: 201, body: web });
    await page.goto(platformsPage);
    await hydrated(page);
    await page.getByRole("button", { name: "Add platform" }).click();
    const dialog = page.getByRole("dialog", { name: "Add platform" });
    await expect(dialog.getByLabel("Identifier")).toHaveAttribute(
      "placeholder",
      "https://app.example.com",
    );
    await dialog.getByLabel("Type").click();
    await page.getByRole("option", { name: "iOS" }).click();
    await expect(dialog.getByLabel("Identifier")).toHaveAttribute(
      "placeholder",
      "com.example.app",
    );
    await dialog.getByLabel("Type").click();
    await page.getByRole("option", { name: "Web" }).click();

    api.set("GET /v1/platforms", { status: 200, body: listPage([web]) });
    await dialog.getByLabel("Name").fill("Web app");
    await dialog.getByLabel("Identifier").fill("https://app.example.com");
    await dialog.getByRole("button", { name: "Add platform" }).click();

    await expect(dialog).toBeHidden();
    await expect(
      page.getByRole("region", { name: "Platforms" }).getByText("Web app"),
    ).toBeVisible();
    const sent = api.sent("POST /v1/platforms")[0];
    expect(sent.body).toEqual({
      type: "web",
      name: "Web app",
      identifier: "https://app.example.com",
    });
    expect(sent.headers["orvano-project"]).toBe(sampleProject.id);
  });

  test("a refused identifier shows the server's rule on the field", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/platforms",
      problem(400, "request.validation_failed", "Bad.", {
        errors: [
          {
            in: "body",
            field: "identifier",
            code: "invalid_format",
            detail: "A web origin holds no wildcard (*).",
          },
        ],
      }),
    );
    await page.goto(platformsPage);
    await hydrated(page);
    await page.getByRole("button", { name: "Add platform" }).click();
    const dialog = page.getByRole("dialog", { name: "Add platform" });
    await dialog.getByLabel("Name").fill("Web");
    await dialog.getByLabel("Identifier").fill("https://*.example.com");
    await dialog.getByRole("button", { name: "Add platform" }).click();
    await expect(
      dialog.getByText("A web origin holds no wildcard (*)."),
    ).toBeVisible();
  });

  test("edits the name and identifier but not the type", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/platforms", { status: 200, body: listPage([web]) });
    api.set(`PATCH /v1/platforms/${web.id}`, {
      status: 200,
      body: { ...web, name: "Web" },
    });
    await page.goto(platformsPage);
    await hydrated(page);
    await page.getByRole("button", { name: "Edit Web app" }).click();
    const dialog = page.getByRole("dialog", { name: "Edit platform" });
    await expect(dialog.getByLabel("Type")).toHaveCount(0);
    await dialog.getByLabel("Name").fill("Web");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toBeHidden();
    expect(api.sent(`PATCH /v1/platforms/${web.id}`)[0].body).toEqual({
      name: "Web",
      identifier: "https://app.example.com",
    });
  });

  test("removes a platform after a confirm", async ({ page, api }) => {
    api.set("GET /v1/platforms", { status: 200, body: listPage([web]) });
    api.set(`DELETE /v1/platforms/${web.id}`, { status: 204 });
    await page.goto(platformsPage);
    await hydrated(page);
    await page.getByRole("button", { name: "Remove Web app" }).click();
    api.set("GET /v1/platforms", { status: 200, body: listPage([]) });
    await page
      .getByRole("dialog", { name: "Remove Web app?" })
      .getByRole("button", { name: "Remove platform" })
      .click();
    await expect(
      page.getByText("No platforms yet.", { exact: false }),
    ).toBeVisible();
    expect(api.sent(`DELETE /v1/platforms/${web.id}`)).toHaveLength(1);
  });

  test("a viewer sees the platforms but no controls", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/platforms", { status: 200, body: listPage([web]) });
    await page.goto(platformsPage);
    await expect(page.getByText("Web app")).toBeVisible();
    await expect(
      page.getByRole("button", { name: "Add platform" }),
    ).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: "Edit Web app" }),
    ).toHaveCount(0);
  });
});

test.describe("project settings, members", () => {
  test("lists the members read only with a link to Members", async ({
    page,
  }) => {
    await page.goto(membersPage);
    const members = page.getByRole("region", { name: "Project members" });
    await expect(members.getByText(adminMember.name!)).toBeVisible();
    await expect(members.getByText("Admin")).toBeVisible();
    await expect(members.getByRole("combobox")).toHaveCount(0);
    await expect(
      members.getByRole("link", { name: "Manage members" }),
    ).toHaveAttribute("href", "/console/members/");
  });
});

test.describe("project settings, delete", () => {
  test("the delete button enables only for the exact name, then lands on Projects without the card", async ({
    page,
    api,
  }) => {
    api.set(`DELETE /v1/projects/${sampleProject.id}`, { status: 204 });
    await page.goto(deletePage);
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
    await page.goto(deletePage);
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
    await page.goto(deletePage);
    await hydrated(page);
    await axe(page);
    await page
      .getByRole("region", { name: "Delete project" })
      .getByRole("button", { name: "Delete project" })
      .click();
    await expect(page.getByRole("dialog")).toBeVisible();
    await axe(page);
  });

  test(`axe finds nothing on Settings with platforms and the platform dialog in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/platforms", {
      status: 200,
      body: listPage([web, plain]),
    });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(platformsPage);
    await hydrated(page);
    await axe(page);
    await page.getByRole("button", { name: "Add platform" }).click();
    await expect(page.getByRole("dialog")).toBeVisible();
    await axe(page);
  });
}
