import type { Page } from "@playwright/test";

import type { Project, Session } from "@orvano/management";

import { pages } from "../src/router/pages";
import { tablePath } from "./database";
import {
  expect,
  page as apiPage,
  sampleProject,
  sampleSchema,
  signedIn,
  table,
  test,
  type ApiMock,
} from "./fixtures";
import { hydrated, path, projectPath } from "./helpers";
import { paletteActionIds, paletteActions } from "../src/palette/actions";
import {
  answerResources,
  effects,
  expectEffect,
  item,
  openPalette,
  orders,
  shipped,
  runAction,
  otherKey,
  palette,
  paletteInput,
  paletteKey,
} from "./palette";

test.describe("opening and closing (spec 0088, AC-1 to AC-3)", () => {
  test("the shortcut opens and closes it, and focus returns", async ({
    page,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    const key = await paletteKey(page);
    await page.keyboard.press(key);
    await expect(palette(page)).toBeVisible();
    await expect(paletteInput(page)).toBeFocused();
    await expect(paletteInput(page)).toHaveAttribute(
      "aria-label",
      "Search or run a command",
    );
    await page.keyboard.press(key);
    await expect(palette(page)).toBeHidden();
  });

  test("the other platform's modifier does nothing", async ({ page }) => {
    await page.goto(path("/"));
    await hydrated(page);
    await page.keyboard.press(await otherKey(page));
    await expect(palette(page)).toBeHidden();
  });

  test("the trigger opens it and focus returns to the trigger on Escape", async ({
    page,
  }) => {
    await page.goto(path("/"));
    await hydrated(page);
    const trigger = page.getByRole("button", {
      name: "Search or run a command",
    });
    await expect(trigger).toHaveAttribute("aria-haspopup", "dialog");
    await trigger.click();
    await expect(palette(page)).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(palette(page)).toBeHidden();
    await expect(trigger).toBeFocused();
  });

  test("a Go to item moves to its page", async ({ page }) => {
    await openPalette(page, projectPath("/project/overview/"));
    await paletteInput(page).fill("logs");
    await page.keyboard.press("Enter");
    await expect(palette(page)).toBeHidden();
    await expect(page).toHaveURL(/\/console\/project\/logs\/\?project=/);
    await expect(page.locator("#route-announcer")).toHaveText("Logs");
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  });
});

test.describe("page actions through an intent (spec 0088, AC-13, AC-14)", () => {
  test("New table opens the Database frame's dialog from another area", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
    await openPalette(page, projectPath("/project/overview/"));
    await paletteInput(page).fill("new table");
    await palette(page).getByRole("option", { name: "New table" }).click();
    await expect(page).toHaveURL(/\/console\/project\/database\/\?project=/);
    const dialog = page.getByRole("dialog", { name: "New table" });
    await expect(dialog).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(dialog).toBeHidden();
  });

  test("Add column asks for a table, then opens its Schema tab and dialog; closing returns focus to Add column", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/db/default/schema", { status: 200, body: sampleSchema });
    await openPalette(page, projectPath("/project/overview/"));
    await paletteInput(page).fill("add col");
    await page.keyboard.press("Enter");
    const input = paletteInput(page);
    await expect(input).toHaveAttribute(
      "aria-label",
      "Add column. Choose a table",
    );
    await expect(input).toHaveValue("");
    // Backspace on the empty input goes back with the earlier query.
    await page.keyboard.press("Backspace");
    await expect(input).toHaveValue("add col");
    await page.keyboard.press("Enter");
    await palette(page)
      .getByRole("option", { name: /^posts/ })
      .click();
    await expect(page).toHaveURL(
      /\/console\/project\/database\/schema\/\?project=.*&table=posts$/,
    );
    const dialog = page.getByRole("dialog", { name: "Add column to posts" });
    await expect(dialog).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(
      page.getByRole("button", { name: "Add column", exact: true }),
    ).toBeFocused();
  });
});

test.describe("every catalog action runs its owner's function (spec 0088, AC-8, AC-12, AC-13, AC-19)", () => {
  for (const id of paletteActionIds) {
    test(id, async ({ page, api }) => {
      answerResources(api);
      const seen = { chooser: false, opened: [] as string[] };
      // A new tab to another site never leaves the test: its address is noted and answered here.
      await page.context().route("https://github.com/**", async (route) => {
        seen.opened.push(route.request().url());
        await route.fulfill({ contentType: "text/html", body: "" });
      });
      page.on("filechooser", () => {
        seen.chooser = true;
      });
      await openPalette(page, projectPath("/project/overview/"));
      await runAction(page, id, paletteActions[id].text.replace(/…$/, ""));
      await expectEffect(page, api, effects[id], seen);
    });
  }
});

const staging: Project = {
  ...sampleProject,
  id: "prj_01jf8k2m4q00000000000000st",
  name: "recipes-staging",
};

const as = (role: "viewer" | "developer" | "admin"): Session => ({
  ...signedIn,
  role,
});

test.describe("where the shortcut works (spec 0088, AC-1)", () => {
  test("from a text field and from the SQL editor", async ({ page }) => {
    await page.goto(projectPath("/project/settings/"));
    await hydrated(page);
    await page.getByLabel("Name", { exact: true }).focus();
    await page.keyboard.press(await paletteKey(page));
    await expect(palette(page)).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(page.getByLabel("Name", { exact: true })).toBeFocused();

    await page.goto(projectPath("/project/database/sql/"));
    await hydrated(page);
    await page.getByLabel("Query", { exact: true }).focus();
    await page.keyboard.press(await paletteKey(page));
    await expect(palette(page)).toBeVisible();
  });

  test("does nothing inside another dialog or the project switcher", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/overview/"));
    await hydrated(page);
    const key = await paletteKey(page);
    await page.getByRole("button", { name: /switch project/ }).click();
    await expect(
      page.getByRole("combobox", { name: "Search projects" }),
    ).toBeFocused();
    await page.keyboard.press(key);
    await expect(palette(page)).toBeHidden();
    await page.keyboard.press("Escape");

    await page.getByRole("button", { name: /^Account:/ }).click();
    await page.getByRole("menuitem", { name: "Change password" }).click();
    const dialog = page.getByRole("dialog", { name: "Change password" });
    await expect(dialog).toBeVisible();
    await page.keyboard.press(key);
    await expect(palette(page)).toBeHidden();
    await expect(dialog).toBeVisible();
  });

  test("is absent on the sign in page", async ({ page, api }) => {
    api.signedOut();
    await page.goto(path("/sign-in/"));
    await hydrated(page);
    await page.keyboard.press(await paletteKey(page));
    await expect(palette(page)).toBeHidden();
    await expect(
      page.getByRole("button", { name: "Search or run a command" }),
    ).toHaveCount(0);
  });
});

test.describe("what each role gets (spec 0088, AC-4, AC-16)", () => {
  test("a viewer gets pages and in place actions, and no change action", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", { status: 200, body: as("viewer") });
    answerResources(api);
    await openPalette(page, projectPath("/project/overview/"));
    for (const id of paletteActionIds) {
      const minRole = paletteActions[id].minRole;
      await expect(item(page, id)).toHaveCount(minRole === "viewer" ? 1 : 0);
    }
    await expect(item(page, "auditLog")).toHaveCount(0);
    await expect(item(page, "logs")).toHaveCount(1);
  });

  test("a developer gets no admin action and no admin page", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", { status: 200, body: as("developer") });
    answerResources(api);
    await openPalette(page, projectPath("/project/overview/"));
    for (const id of paletteActionIds) {
      const minRole = paletteActions[id].minRole;
      await expect(item(page, id)).toHaveCount(minRole === "admin" ? 0 : 1);
    }
    for (const key of [
      "auditLog",
      "instanceSettings",
      "settingsDelete",
      "setupCheck",
    ]) {
      await expect(item(page, key)).toHaveCount(0);
    }
  });

  test("every page item opens its page", async ({ page }) => {
    test.slow();
    await openPalette(page, projectPath("/project/overview/"));
    // One by one: `evaluateAll` over a role crashes Playwright's Firefox here.
    const items = palette(page)
      .getByRole("group", { name: "Go to" })
      .locator("[cmdk-item]");
    const values = await Promise.all(
      (await items.all()).map((one) => one.getAttribute("data-value")),
    );
    expect(values.length).toBeGreaterThan(30);
    await page.keyboard.press("Escape");
    // One page after the other, each opened from the last through the palette: project pages first, since an
    // instance page has no project and lists none of them (AC-5).
    const key = await paletteKey(page);
    const ordered = (values as (keyof typeof pages)[]).toSorted(
      (a, b) =>
        Number(pages[a].rail !== "service") -
        Number(pages[b].rail !== "service"),
    );
    for (const target of ordered) {
      await page.keyboard.press(key);
      await item(page, target).click();
      await expect(page).toHaveTitle(`${pages[target].title} · Orvano`);
      await expect(palette(page)).toBeHidden();
    }
  });
});

test("a destructive action is marked and only opens its confirm (spec 0088, AC-17)", async ({
  page,
  api,
}) => {
  answerResources(api);
  await openPalette(page, projectPath("/project/overview/"));
  await paletteInput(page).fill("delete bucket");
  const option = item(page, "storage.delete_bucket");
  await expect(option).toHaveText(/Delete bucket…/);
  await expect(option).toHaveAccessibleDescription("Destructive.");
  await option.click();
  await item(page, "bucket:photos").click();
  await expect(
    page.getByRole("dialog", { name: "Delete photos?" }),
  ).toBeVisible();
  expect(api.sent("DELETE /v1/storage/buckets/photos")).toHaveLength(0);
});

test.describe("resources and projects (spec 0088, AC-6, AC-7, AC-9)", () => {
  test("show only with text, from the address's project, and follow a project switch", async ({
    page,
    api,
  }) => {
    answerResources(api);
    api.set("GET /v1/projects", {
      status: 200,
      body: apiPage([sampleProject, staging]),
    });
    api.set(`GET /v1/projects/${staging.id}`, { status: 200, body: staging });
    await openPalette(page, projectPath("/project/overview/"));
    await expect(item(page, "table:posts")).toHaveCount(0);
    await paletteInput(page).fill("posts");
    await expect(item(page, "table:posts")).toBeVisible();
    await expect(item(page, "open:table:posts")).toBeVisible();
    await paletteInput(page).fill("recipes");
    await expect(item(page, `project:${sampleProject.id}`)).toContainText(
      "recipes-prod",
    );
    await item(page, `project:${staging.id}`).click();
    await expect(page).toHaveURL(
      new RegExp(`/console/project/overview/\\?project=${staging.id}$`),
    );

    // The other project's tables, read under its own key.
    api.set("GET /v1/db/default/schema", {
      status: 200,
      body: { ...sampleSchema, tables: [table("orders", [])] },
    });
    await page.keyboard.press(await paletteKey(page));
    await paletteInput(page).fill("posts");
    await expect(item(page, "table:orders")).toHaveCount(0);
    await paletteInput(page).fill("orders");
    await expect(item(page, "table:orders")).toBeVisible();
    await expect(item(page, "table:posts")).toHaveCount(0);
  });

  test("Open posts in… lists its tabs", async ({ page, api }) => {
    answerResources(api);
    await openPalette(page, projectPath("/project/overview/"));
    await paletteInput(page).fill("posts");
    await item(page, "open:table:posts").click();
    await palette(page)
      .getByRole("option", { name: /posts › Indexes/ })
      .click();
    await expect(page).toHaveURL(
      /\/console\/project\/database\/indexes\/\?project=.*&table=posts$/,
    );
  });

  test("no results says so, and the count is announced", async ({ page }) => {
    await openPalette(page, projectPath("/project/overview/"));
    const count = palette(page).getByRole("status");
    await paletteInput(page).fill("zzzz qqqq");
    await expect(palette(page)).toContainText("No results for “zzzz qqqq”.");
    await expect(count).toHaveText("No results");
    await paletteInput(page).fill("audit log");
    await expect(count).toHaveText(/^\d+ results?$/);
  });

  test("Escape in the target step goes back; the address's table is listed first", async ({
    page,
    api,
  }) => {
    answerResources(api);
    await openPalette(page, tablePath("schema", "posts"));
    await paletteInput(page).fill("add index");
    await item(page, "database.add_index").click();
    const first = palette(page).getByRole("option").first();
    await expect(first).toHaveAccessibleName(/^posts ?, table, open now$/);
    await page.keyboard.press("Escape");
    await expect(palette(page)).toBeVisible();
    await expect(paletteInput(page)).toHaveValue("add index");
    await page.keyboard.press("Escape");
    await expect(palette(page)).toBeHidden();
  });
});

test.describe("intents that must not run (spec 0088, AC-13)", () => {
  test("a gate that refuses announces it and opens nothing", async ({
    page,
    api,
  }) => {
    answerResources(api);
    api.set(`GET /v1/webhooks/${orders.id}`, {
      status: 200,
      body: { ...orders, enabled: false },
    });
    await openPalette(page, projectPath("/project/overview/"));
    await runAction(page, "webhooks.send_test", "send test");
    await expect(page.locator("#palette-announcer")).toHaveText(
      "You cannot send test event here.",
    );
    expect(api.sent(`POST /v1/webhooks/${orders.id}/send_test`)).toHaveLength(
      0,
    );
  });

  test("an intent followed by a move elsewhere is dropped", async ({
    page,
    api,
  }) => {
    answerResources(api);
    // Hold the endpoint, so the page is not ready when the move happens.
    let release = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    await page.route(`**/v1/webhooks/${orders.id}`, async (route) => {
      await held;
      await route.fallback();
    });
    await openPalette(page, projectPath("/project/overview/"));
    await runAction(page, "webhooks.send_test", "send test");
    await expect(page).toHaveURL(/webhook=/);
    await page.goBack();
    await expect(page).toHaveURL(/\/project\/overview\//);
    release();
    await page.goForward();
    await expect(
      page.getByRole("button", { name: "Send test event" }),
    ).toBeVisible();
    await page.waitForTimeout(500);
    expect(api.sent(`POST /v1/webhooks/${orders.id}/send_test`)).toHaveLength(
      0,
    );
  });

  test("an intent never runs in another project", async ({ page, api }) => {
    answerResources(api);
    api.set("GET /v1/projects", {
      status: 200,
      body: apiPage([sampleProject, staging]),
    });
    api.set(`GET /v1/projects/${staging.id}`, { status: 200, body: staging });
    let release = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    await page.route(`**/v1/webhooks/${orders.id}`, async (route) => {
      await held;
      await route.fallback();
    });
    await openPalette(page, projectPath("/project/overview/"));
    await runAction(page, "webhooks.send_test", "send test");
    await expect(page).toHaveURL(/webhook=/);
    await page.getByRole("button", { name: /switch project/ }).click();
    await page.getByRole("option", { name: /recipes-staging/ }).click();
    await expect(page).toHaveURL(new RegExp(`project=${staging.id}`));
    release();
    // Back in the first project's deliveries view, which is ready now, nothing is left to run.
    await page.goBack();
    await expect(page).toHaveURL(
      new RegExp(`project=${sampleProject.id}.*webhook=`),
    );
    await expect(
      page.getByRole("button", { name: "Send test event" }),
    ).toBeVisible();
    await page.waitForTimeout(500);
    expect(api.sent(`POST /v1/webhooks/${orders.id}/send_test`)).toHaveLength(
      0,
    );
  });

  test("an intent whose page never gets ready expires with a note", async ({
    page,
    api,
  }) => {
    await page.clock.install();
    answerResources(api);
    await page.route(`**/v1/webhooks/${orders.id}`, () => {
      // Never answered.
    });
    await openPalette(page, projectPath("/project/overview/"));
    await runAction(page, "webhooks.send_test", "send test");
    await expect(page).toHaveURL(/webhook=/);
    await page.clock.fastForward(11_000);
    await expect(page.locator("#palette-announcer")).toHaveText(
      "Send test event could not open. Try again from the page.",
    );
  });
});

test.describe("the leave guard (spec 0088, AC-11)", () => {
  async function dirtyEditor(page: Page, api: ApiMock) {
    answerResources(api);
    api.set("GET /v1/projects", {
      status: 200,
      body: apiPage([sampleProject, staging]),
    });
    api.set(`GET /v1/projects/${staging.id}`, { status: 200, body: staging });
    await page.goto(
      `${projectPath("/project/email/template/")}&key=${shipped.key}`,
    );
    await hydrated(page);
    await page.getByLabel("Subject", { exact: true }).fill("Changed");
  }

  test("asks before a palette move; Cancel stays, Discard moves and runs the action", async ({
    page,
    api,
  }) => {
    await dirtyEditor(page, api);
    await page.keyboard.press(await paletteKey(page));
    await runAction(page, "database.new_table", "new table");
    const ask = page.getByRole("dialog", { name: "Discard unsaved changes?" });
    await expect(ask).toBeVisible();
    await ask.getByRole("button", { name: "Cancel" }).click();
    await expect(ask).toBeHidden();
    await expect(page).toHaveURL(/\/project\/email\/template\//);
    await expect(page.getByLabel("Subject", { exact: true })).toHaveValue(
      "Changed",
    );
    // Focus comes back to the page, so the shortcut works again.
    await expect(page.locator("body")).not.toBeFocused();

    await page.keyboard.press(await paletteKey(page));
    await runAction(page, "database.new_table", "new table");
    await ask.getByRole("button", { name: "Discard changes" }).click();
    await expect(page).toHaveURL(/\/project\/database\/\?project=/);
    await expect(page.getByRole("dialog", { name: "New table" })).toBeVisible();
  });

  test("a held move to another template keeps focus off the page until it happens", async ({
    page,
    api,
  }) => {
    await dirtyEditor(page, api);
    const other = {
      ...shipped,
      id: "tpl_01jf8k2m4q0000000000000002",
      key: "weekly_digest",
      name: "Weekly digest",
    };
    api.set("GET /v1/email/templates", {
      status: 200,
      body: apiPage([shipped, other]),
    });
    api.set(`GET /v1/email/templates/${other.key}`, {
      status: 200,
      body: other,
    });
    await page.keyboard.press(await paletteKey(page));
    await paletteInput(page).fill("weekly");
    await item(page, `email_template:${other.key}`).click();
    const ask = page.getByRole("dialog", { name: "Discard unsaved changes?" });
    await expect(ask).toBeVisible();
    await expect(page.locator("main#main h1")).not.toBeFocused();
    await expect(page.locator("#palette-announcer")).toHaveText("");
    await ask.getByRole("button", { name: "Cancel" }).click();
    await expect(ask).toBeHidden();
    await expect(page).toHaveURL(new RegExp(`key=${shipped.key}`));
    await expect(page.locator("#palette-announcer")).toHaveText("");

    await page.keyboard.press(await paletteKey(page));
    await paletteInput(page).fill("weekly");
    await item(page, `email_template:${other.key}`).click();
    await ask.getByRole("button", { name: "Discard changes" }).click();
    await expect(page).toHaveURL(new RegExp(`key=${other.key}`));
    await expect(page.locator("main#main h1")).toBeFocused();
  });

  test("Cancel drops the action that waited on the move", async ({
    page,
    api,
  }) => {
    await dirtyEditor(page, api);
    await page.keyboard.press(await paletteKey(page));
    await runAction(page, "database.new_table", "new table");
    const ask = page.getByRole("dialog", { name: "Discard unsaved changes?" });
    await ask.getByRole("button", { name: "Cancel" }).click();
    await expect(ask).toBeHidden();
    // Reaching the Database page another way later opens nothing.
    await page.getByRole("link", { name: "Database" }).first().click();
    await ask.getByRole("button", { name: "Discard changes" }).click();
    await expect(page).toHaveURL(/\/project\/databases\/\?project=/);
    await page.waitForTimeout(500);
    await expect(page.getByRole("dialog", { name: "New table" })).toHaveCount(
      0,
    );
  });

  test("asks before a project switcher move", async ({ page, api }) => {
    await dirtyEditor(page, api);
    await page.getByRole("button", { name: /switch project/ }).click();
    await page.getByRole("option", { name: /recipes-staging/ }).click();
    await expect(
      page.getByRole("dialog", { name: "Discard unsaved changes?" }),
    ).toBeVisible();
  });
});

test.describe("recents (spec 0088, AC-15)", () => {
  test("survive a reload, follow the project rule, stay per account and go on sign out", async ({
    page,
    api,
  }) => {
    await openPalette(page, projectPath("/project/overview/"));
    await paletteInput(page).fill("logs");
    await item(page, "logs").click();
    await expect(page).toHaveURL(/\/project\/logs\//);

    await page.reload();
    await hydrated(page);
    await page.keyboard.press(await paletteKey(page));
    const recent = palette(page).getByRole("group", { name: "Recent" });
    await expect(recent.getByRole("option")).toHaveText([/^Logs/]);
    await page.keyboard.press("Escape");

    // Outside a project only instance pages show.
    await openPalette(page, path("/members/"));
    await expect(recent).toHaveCount(0);
    await page.keyboard.press("Escape");

    // Another account on this browser sees none of them.
    api.set("GET /v1/account/session", {
      status: 200,
      body: {
        ...signedIn,
        account: { ...signedIn.account, id: "acc_01jf8k2m4q0000000000000001" },
      },
    });
    await openPalette(page, projectPath("/project/overview/"));
    await expect(recent).toHaveCount(0);
    await page.keyboard.press("Escape");

    // Sign out removes the account's recents.
    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    api.set("DELETE /v1/account/session", { status: 204 });
    await openPalette(page, projectPath("/project/overview/"));
    await expect(recent.getByRole("option")).toHaveText([/^Logs/]);
    await runAction(page, "account.sign_out", "sign out");
    await expect
      .poll(() =>
        page.evaluate(
          (key) => localStorage.getItem(key),
          `orvano:palette:${signedIn.account.id}`,
        ),
      )
      .toBeNull();
  });
});

test("a recent table keeps its database and opens there from another database (spec 0094, AC-26)", async ({
  page,
}) => {
  await page.addInitScript(
    ([key, project]) => {
      window.localStorage.setItem(
        key,
        JSON.stringify({
          v: 1,
          recent: [
            {
              kind: "table",
              key: "events",
              project,
              label: "events",
              database: "analytics",
            },
          ],
        }),
      );
    },
    [`orvano:palette:${signedIn.account.id}`, sampleProject.id],
  );
  await openPalette(page, projectPath("/project/overview/"));
  const recent = palette(page).getByRole("group", { name: "Recent" });
  await expect(recent.getByRole("option")).toHaveText([/^events/]);
  await recent.getByRole("option").first().click();
  await expect(page).toHaveURL(/[?&]database=analytics(&|$)/);
  await expect(page).toHaveURL(/[?&]table=events(&|$)/);
});

test("⌘ or Ctrl Enter opens the page in a new tab and keeps the palette open (spec 0088, AC-11)", async ({
  page,
  context,
}) => {
  await openPalette(page, projectPath("/project/overview/"));
  await paletteInput(page).fill("logs");
  await expect(item(page, "logs")).toHaveAttribute("data-selected", "true");
  const opened = context.waitForEvent("page");
  await page.keyboard.press((await paletteKey(page)).replace("k", "Enter"));
  const tab = await opened;
  await expect(tab).toHaveURL(/\/console\/project\/logs\/\?project=/);
  await expect(palette(page)).toBeVisible();
});
