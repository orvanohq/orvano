import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { Webhook, WebhookWithSecret } from "@orvano/management";

import {
  expect,
  type ApiMock,
  page as apiPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const webhooksPath = projectPath("/project/webhooks/");

const orders: Webhook = {
  id: "whk_01jf8k2m4q0000000000000001",
  url: "https://api.example.com/orvano",
  events: ["db.row.created", "db.posts.*"],
  description: "Orders",
  enabled: true,
  secret_rotated_at: null,
  previous_secret_expires_at: null,
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
  last_delivery: {
    id: "msg_01jf8k2m4q0000000000000001",
    event_type: "db.row.created",
    status: "failed",
    response_status: 500,
    error: "http_status",
    created_at: "2026-12-10T12:01:00.000000Z",
    completed_at: "2026-12-10T12:01:01.000000Z",
  },
};

const paused: Webhook = {
  ...orders,
  id: "whk_01jf8k2m4q0000000000000002",
  url: "https://hooks.example.com/paused",
  events: ["*"],
  description: null,
  enabled: false,
  last_delivery: null,
};

const secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";

function ok(body: unknown, status = 200) {
  return { status, body };
}

function asRole(api: ApiMock, role: "viewer" | "developer") {
  api.set("GET /v1/account/session", ok({ ...signedIn, role }));
}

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
  return page.getByRole("region", { name: "Endpoints", exact: true });
}

test.describe("webhooks page (spec 0057, AC-23)", () => {
  test("replaces the stub and lists URL, patterns, on or off and the last delivery in words", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders, paused])));
    await page.goto(webhooksPath);
    await hydrated(page);
    await expect(page).toHaveTitle("Webhooks · Orvano");
    await expect(page.getByText("isn't built yet")).toHaveCount(0);
    const first = section(page).getByRole("row", { name: /api\.example\.com/ });
    await expect(first).toContainText("db.row.created, db.posts.*");
    await expect(first).toContainText("On");
    await expect(first).toContainText("Failed (500): Error status");
    const second = section(page).getByRole("row", { name: /paused/ });
    await expect(second).toContainText("Off");
    await expect(second).toContainText("None yet");
    expect(api.sent("GET /v1/webhooks")[0]!.headers["orvano-project"]).toBe(
      sampleProject.id,
    );
  });

  test("an empty project says so", async ({ page }) => {
    await page.goto(webhooksPath);
    await hydrated(page);
    await expect(section(page).getByText("No webhooks yet.")).toBeVisible();
  });

  test("creates with picked types and free patterns, then shows the secret once until Done", async ({
    page,
    api,
  }) => {
    const made: WebhookWithSecret = {
      ...paused,
      url: "https://api.example.com/new",
      events: ["user.created", "db.posts.*"],
      enabled: true,
      secret,
    };
    api.set("POST /v1/webhooks", ok(made, 201));
    api.set(
      "GET /v1/webhooks",
      ok(apiPage([])),
      ok(apiPage([{ ...made, secret: undefined } as unknown as Webhook])),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Add webhook" }).click();
    const dialog = page.getByRole("dialog", { name: "Add webhook" });

    await dialog.getByRole("button", { name: "Add webhook" }).click();
    await expect(
      dialog.getByText("Enter the URL Orvano posts to."),
    ).toBeVisible();
    await expect(
      dialog.getByText("Pick at least one event, or enter a pattern."),
    ).toBeVisible();
    expect(api.sent("POST /v1/webhooks")).toHaveLength(0);

    await dialog.getByLabel("URL").fill("https://api.example.com/new");
    await dialog.getByRole("checkbox", { name: "user.created" }).check();
    await dialog.getByLabel("More patterns (optional)").fill("db.posts.*\n");
    await dialog.getByRole("button", { name: "Add webhook" }).click();

    const reveal = page.getByRole("dialog", {
      name: "Your webhook's signing secret",
    });
    await expect(reveal.getByLabel("Signing secret")).toHaveValue(secret);
    expect(api.sent("POST /v1/webhooks")[0]!.body).toEqual({
      url: "https://api.example.com/new",
      events: ["user.created", "db.posts.*"],
    });
    await page.keyboard.press("Escape");
    await expect(reveal).toBeVisible();
    await reveal.getByRole("button", { name: "Done" }).click();
    await expect(reveal).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: "Add webhook" }),
    ).toBeFocused();
    await expect(
      section(page).getByRole("row", { name: /api\.example\.com\/new/ }),
    ).toBeVisible();
  });

  test("a refused address lands on the URL field", async ({ page, api }) => {
    api.set(
      "POST /v1/webhooks",
      problem(
        422,
        "webhook.url_not_allowed",
        "Webhooks reach only public addresses.",
        {
          hint: "An operator can allow a private range.",
        },
      ),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await page.getByRole("button", { name: "Add webhook" }).click();
    const dialog = page.getByRole("dialog", { name: "Add webhook" });
    await dialog.getByLabel("URL").fill("https://10.0.0.1/hook");
    await dialog.getByRole("checkbox", { name: "user.created" }).check();
    await dialog.getByRole("button", { name: "Add webhook" }).click();
    await expect(
      dialog.getByText("Webhooks reach only public addresses."),
    ).toBeVisible();
    await expect(dialog.getByLabel("URL")).toHaveAttribute(
      "aria-invalid",
      "true",
    );
    await expect(dialog.getByLabel("URL")).toBeFocused();
  });

  test("edit sends only what changed, and turning off is one field", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders])));
    api.set(
      `PATCH /v1/webhooks/${orders.id}`,
      ok({ ...orders, enabled: false }),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await page.getByRole("button", { name: `Edit ${orders.url}` }).click();
    const dialog = page.getByRole("dialog", { name: "Edit webhook" });
    await expect(
      dialog.getByRole("checkbox", { name: "db.row.created" }),
    ).toBeChecked();
    await expect(dialog.getByLabel("More patterns (optional)")).toHaveValue(
      "db.posts.*",
    );
    await dialog.getByRole("checkbox", { name: "On" }).uncheck();
    await dialog.getByLabel("Description (optional)").fill("");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toHaveCount(0);
    expect(api.sent(`PATCH /v1/webhooks/${orders.id}`)[0]!.body).toEqual({
      description: null,
      enabled: false,
    });
    await expect(
      page.getByRole("button", { name: `Edit ${orders.url}` }),
    ).toBeFocused();
  });

  test("rotates with a grace choice and shows the new secret once", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders])));
    api.set(
      `POST /v1/webhooks/${orders.id}/rotate_secret`,
      ok({ ...orders, secret }),
    );
    await page.goto(webhooksPath);
    await hydrated(page);
    await page
      .getByRole("button", { name: `Rotate the secret of ${orders.url}` })
      .click();
    const dialog = page.getByRole("dialog", {
      name: "Rotate the signing secret?",
    });
    await expect(dialog.getByRole("radio", { name: "24 hours" })).toBeChecked();
    await dialog
      .getByRole("radio", { name: "None, stop the old secret now" })
      .check();
    await dialog.getByRole("button", { name: "Rotate secret" }).click();
    const reveal = page.getByRole("dialog", {
      name: "Your new signing secret",
    });
    await expect(reveal.getByLabel("Signing secret")).toHaveValue(secret);
    expect(
      api.sent(`POST /v1/webhooks/${orders.id}/rotate_secret`)[0]!.body,
    ).toEqual({ grace_seconds: 0 });
    await reveal.getByRole("button", { name: "Done" }).click();
    await expect(reveal).toHaveCount(0);
  });

  test("delete names the URL in its confirm", async ({ page, api }) => {
    api.set("GET /v1/webhooks", ok(apiPage([orders])), ok(apiPage([])));
    api.set(`DELETE /v1/webhooks/${orders.id}`, {
      status: 204,
      body: undefined,
    });
    await page.goto(webhooksPath);
    await hydrated(page);
    await page.getByRole("button", { name: `Delete ${orders.url}` }).click();
    const dialog = page.getByRole("dialog", { name: "Delete this webhook?" });
    await expect(dialog).toContainText(orders.url);
    await dialog.getByRole("button", { name: "Delete webhook" }).click();
    await expect(section(page).getByText("No webhooks yet.")).toBeVisible();
    expect(api.sent(`DELETE /v1/webhooks/${orders.id}`)).toHaveLength(1);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds nothing on the list and every dialog in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/webhooks", ok(apiPage([orders, paused])));
      api.set("POST /v1/webhooks", ok({ ...paused, secret }, 201));
      api.set(
        `POST /v1/webhooks/${orders.id}/rotate_secret`,
        ok({ ...orders, secret }),
      );
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(webhooksPath);
      await hydrated(page);
      await expect(
        section(page).getByRole("row", { name: /paused/ }),
      ).toBeVisible();
      await axe(page);

      await page.getByRole("button", { name: "Add webhook" }).click();
      const add = page.getByRole("dialog", { name: "Add webhook" });
      await add.getByRole("button", { name: "Add webhook" }).click();
      await expect(
        add.getByText("Enter the URL Orvano posts to."),
      ).toBeVisible();
      await axe(page);
      await add.getByLabel("URL").fill("https://hooks.example.com/paused");
      await add.getByLabel("More patterns (optional)").fill("*");
      await add.getByRole("button", { name: "Add webhook" }).click();
      await expect(
        page.getByRole("dialog", { name: "Your webhook's signing secret" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Done" }).click();

      await page.getByRole("button", { name: `Edit ${orders.url}` }).click();
      await expect(
        page.getByRole("dialog", { name: "Edit webhook" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Cancel" }).click();

      await page
        .getByRole("button", { name: `Rotate the secret of ${orders.url}` })
        .click();
      await expect(
        page.getByRole("dialog", { name: "Rotate the signing secret?" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Rotate secret" }).click();
      await expect(
        page.getByRole("dialog", { name: "Your new signing secret" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Done" }).click();

      await page.getByRole("button", { name: `Delete ${orders.url}` }).click();
      await expect(
        page.getByRole("dialog", { name: "Delete this webhook?" }),
      ).toBeVisible();
      await axe(page);
      await page.getByRole("button", { name: "Cancel" }).click();
    });

    test(`a viewer reads the list with no controls, and axe finds nothing in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      asRole(api, "viewer");
      api.set("GET /v1/webhooks", ok(apiPage([orders])));
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(webhooksPath);
      await hydrated(page);
      await expect(
        page.getByText(
          "Developers and admins can add, change and delete webhooks.",
        ),
      ).toBeVisible();
      await expect(
        section(page).getByRole("row", { name: /api\.example/ }),
      ).toBeVisible();
      await expect(
        page.getByRole("button", { name: "Add webhook" }),
      ).toHaveCount(0);
      await expect(page.getByRole("button", { name: /^Edit / })).toHaveCount(0);
      await expect(page.getByRole("button", { name: /^Delete / })).toHaveCount(
        0,
      );
      await axe(page);
    });
  }
});
