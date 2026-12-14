import { expect, sampleProject, signedIn, test } from "./fixtures";
import { hydrated, path, projectPath } from "./helpers";

/**
 * Spec 0074, AC-13 (Beta): the session gate, `safeNext`, the CSRF header and the entry pages behave exactly as they
 * did on Next.js, now through React Router.
 */
test.describe("the session gate on the Vite console (spec 0074, AC-13)", () => {
  test("a signed out deep link with a query goes to sign in and comes back to the same address", async ({
    page,
    api,
  }) => {
    api.signedOut();
    const logs = `/console/project/logs/?project=${sampleProject.id}&level=error`;
    await page.goto(projectPath("/project/logs/") + "&level=error");
    await expect(page).toHaveURL(
      `http://localhost:3100/console/sign-in/?next=${encodeURIComponent(logs)}`,
    );

    // The gate's redirect is a page change: announced and focused (AC-5, AC-6).
    await expect(page.locator("#route-announcer")).toHaveText("Sign in");
    await expect(
      page.getByRole("heading", { level: 1, name: "Sign in" }),
    ).toBeFocused();

    api.set("POST /v1/account/sessions", {
      status: 201,
      body: signedIn,
      headers: { Location: "/v1/account/session" },
    });
    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    await page.getByLabel("Email").fill("ada@example.com");
    await page.getByLabel("Password").fill("correct horse battery");
    await page.getByRole("button", { name: "Sign in" }).click();
    await expect(page).toHaveURL(`http://localhost:3100${logs}`);
    await expect(page).toHaveTitle("Logs · Orvano");
  });

  test("a project address that is no project returns to Projects without a history entry", async ({
    page,
  }) => {
    await page.goto(path("/members/"));
    await hydrated(page);
    await page.goto(projectPath("/project/logs/", "prj_bad"));
    await expect(page).toHaveURL("http://localhost:3100/console/");
    await page.goBack();
    await expect(page).toHaveURL(/\/console\/members\/$/);
  });

  test("POST, PATCH and DELETE carry the CSRF header", async ({
    page,
    api,
  }) => {
    const created = {
      ...sampleProject,
      id: "prj_01jf8k2m4q0000000000000009",
      name: "field-notes",
    };
    api.set("POST /v1/projects", { status: 201, body: created });
    api.set(`GET /v1/projects/${created.id}`, { status: 200, body: created });
    await page.goto(path("/"));
    await hydrated(page);
    await page.getByRole("button", { name: "New project" }).click();
    const newProject = page.getByRole("dialog", { name: "New project" });
    await newProject.getByLabel("Name").fill("field-notes");
    await newProject.getByRole("button", { name: "Create project" }).click();
    await expect(page).toHaveURL(new RegExp(`project=${created.id}$`));

    api.set(`PATCH /v1/projects/${sampleProject.id}`, {
      status: 200,
      body: { ...sampleProject, name: "recipes-live" },
    });
    api.set(`DELETE /v1/projects/${sampleProject.id}`, { status: 204 });
    await page.goto(projectPath("/project/settings/"));
    await hydrated(page);
    // After the rename the project reads back with its new name.
    api.set(`GET /v1/projects/${sampleProject.id}`, {
      status: 200,
      body: { ...sampleProject, name: "recipes-live" },
    });
    const general = page.getByRole("region", { name: "General" });
    await general.getByLabel("Name").fill("recipes-live");
    await general.getByRole("button", { name: "Save" }).click();
    await expect(general.getByText("Saved.")).toBeVisible();

    // Delete project is its own Settings page (spec 0074, AC-23); the panel link keeps the renamed project in memory.
    await page
      .getByRole("navigation", { name: "Settings" })
      .getByRole("link", { name: "Delete project" })
      .click();
    await page
      .getByRole("region", { name: "Delete project" })
      .getByRole("button", { name: "Delete project" })
      .click();
    const dialog = page.getByRole("dialog", { name: "Delete recipes-live?" });
    await dialog.getByRole("textbox").fill("recipes-live");
    await dialog.getByRole("button", { name: "Delete project" }).click();
    await expect(page).toHaveURL(/\/console\/$/);

    for (const call of [
      "POST /v1/projects",
      `PATCH /v1/projects/${sampleProject.id}`,
      `DELETE /v1/projects/${sampleProject.id}`,
    ]) {
      expect(api.sent(call)[0].headers["orvano-csrf"], call).toBe(
        "csrf-token-for-tests",
      );
    }
  });
});
