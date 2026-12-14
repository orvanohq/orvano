import AxeBuilder from "@axe-core/playwright";

import type { Project } from "@orvano/management";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, path } from "./helpers";

const devProject: Project = {
  ...sampleProject,
  id: "prj_01jf8k2m4q0000000000000001",
  name: "recipes-dev",
  created_at: "2026-11-20T10:00:00.000000Z",
};

const created: Project = {
  ...sampleProject,
  id: "prj_01jf8k2m4q0000000000000009",
  name: "field-notes",
};

async function axe(page: import("@playwright/test").Page) {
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

test.describe("projects page", () => {
  test("shows each project as a card, newest first, with its ID and created date", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/projects", {
      status: 200,
      body: listPage([sampleProject, devProject]),
    });
    await page.goto(path("/"));

    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Projects",
    );
    await expect(
      page.getByText(
        "2 projects on this instance. Dev and production are separate projects.",
      ),
    ).toBeVisible();
    const cards = page
      .getByRole("list", { name: "Projects" })
      .getByRole("listitem");
    await expect(cards).toHaveCount(2);
    await expect(cards.first().getByRole("link")).toHaveText("recipes-prod");
    await expect(cards.first().getByRole("link")).toHaveAttribute(
      "href",
      `/console/project/overview/?project=${sampleProject.id}`,
    );
    await expect(cards.first().getByText(sampleProject.id)).toBeVisible();
    await expect(cards.first().getByText(/^Created Dec 1, /)).toBeVisible();
    await expect(
      cards
        .first()
        .getByRole("button", { name: "Copy the ID of recipes-prod" }),
    ).toBeVisible();
    // No usage answer for these projects: the cards say so (spec 0084, AC-19).
    await expect(cards.first().getByText("Usage unavailable")).toBeVisible();
  });

  test("loads more while there is a next page and only then counts", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/projects", {
      status: 200,
      body: listPage([sampleProject], "next-page"),
    });
    await page.goto(path("/"));
    await expect(
      page.getByText("Dev and production are separate projects.", {
        exact: true,
      }),
    ).toBeVisible();

    api.set("GET /v1/projects", {
      status: 200,
      body: listPage([devProject]),
    });
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(
      page.getByRole("list", { name: "Projects" }).getByRole("listitem"),
    ).toHaveCount(2);
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    expect(api.sent("GET /v1/projects").at(-1)).toBeTruthy();
  });

  test("the empty state offers New project to a developer", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    api.set("GET /v1/projects", { status: 200, body: listPage([]) });
    await page.goto(path("/"));

    await expect(
      page.getByRole("heading", { level: 2, name: "No projects yet." }),
    ).toBeVisible();
    await expect(
      page.getByRole("button", { name: "New project" }).first(),
    ).toBeVisible();
  });

  test("a viewer sees no New project and is told who can create one", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/projects", { status: 200, body: listPage([]) });
    await page.goto(path("/"));

    await expect(
      page.getByText("Ask a developer or an admin to create one."),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "New project" })).toHaveCount(
      0,
    );
  });

  test("a failed load shows the problem with Try again", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/projects",
      {
        status: 503,
        body: {
          code: "service.unavailable",
          detail: "Down for a moment.",
          hint: "Try again soon.",
        },
        headers: { "Content-Type": "application/problem+json" },
      },
      { status: 200, body: listPage([sampleProject]) },
    );
    await page.goto(path("/"));

    const alert = page
      .getByRole("alert")
      .filter({ hasText: "Down for a moment." });
    await expect(alert).toBeVisible();
    await alert.getByRole("button", { name: "Try again" }).click();
    await expect(
      page.getByRole("list", { name: "Projects" }).getByRole("listitem"),
    ).toHaveCount(1);
  });

  test("shows skeleton cards while loading", async ({ page, api }) => {
    let release: () => void = () => {};
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    await page.route("**/v1/projects", async (route) => {
      await held;
      await route.fallback();
    });
    await page.goto(path("/"));
    await expect(page.getByText("Loading projects")).toBeAttached();
    release();
    await expect(
      page.getByRole("list", { name: "Projects" }).getByRole("listitem"),
    ).toHaveCount(1);
    void api;
  });

  test("New project creates the project and lands on its Overview", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/projects", { status: 201, body: created });
    api.set(`GET /v1/projects/${created.id}`, { status: 200, body: created });
    await page.goto(path("/"));
    await hydrated(page);

    await page.getByRole("button", { name: "New project" }).click();
    const dialog = page.getByRole("dialog", { name: "New project" });
    await dialog.getByLabel("Name").fill("  field-notes ");
    await dialog.getByRole("button", { name: "Create project" }).click();

    await expect(page).toHaveURL(
      new RegExp(`/console/project/overview/\\?project=${created.id}$`),
    );
    expect(api.sent("POST /v1/projects")[0].body).toEqual({
      name: "field-notes",
    });
  });

  test("a taken name shows on the field and keeps the dialog open", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/projects",
      problem(
        409,
        "project.name_taken",
        "A project of the organization is already named 'recipes-prod'.",
      ),
    );
    await page.goto(path("/"));
    await hydrated(page);

    await page.getByRole("button", { name: "New project" }).click();
    const dialog = page.getByRole("dialog", { name: "New project" });
    await dialog.getByLabel("Name").fill("Recipes-Prod");
    await dialog.getByRole("button", { name: "Create project" }).click();

    await expect(
      dialog.getByText(
        "A project already has this name. Names are compared ignoring case.",
      ),
    ).toBeVisible();
    await expect(dialog.getByLabel("Name")).toBeFocused();
  });

  test("an empty name is refused before any request", async ({ page, api }) => {
    await page.goto(path("/"));
    await hydrated(page);
    await page.getByRole("button", { name: "New project" }).click();
    const dialog = page.getByRole("dialog", { name: "New project" });
    await dialog.getByLabel("Name").fill("   ");
    await dialog.getByRole("button", { name: "Create project" }).click();
    await expect(dialog.getByText("Enter a name.")).toBeVisible();
    expect(api.sent("POST /v1/projects")).toHaveLength(0);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds nothing on the page and the open dialog in ${colorScheme}`, async ({
      page,
    }) => {
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(path("/"));
      await hydrated(page);
      await axe(page);
      await page.getByRole("button", { name: "New project" }).click();
      await expect(page.getByRole("dialog")).toBeVisible();
      await axe(page);
    });
  }
});
