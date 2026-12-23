import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";

import type { RoomRule } from "@orvano/management";

import { expect, problem, sampleProject, signedIn, test } from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const realtime = projectPath("/project/realtime/");

const chat: RoomRule = {
  prefix: "chat",
  join: ["users"],
  send: ["label:staff"],
  created_at: "2026-12-10T12:00:00.000000Z",
  updated_at: "2026-12-10T12:00:00.000000Z",
};

const quiet: RoomRule = { ...chat, prefix: "doc.team1", join: [], send: [] };

function rules(...data: RoomRule[]) {
  return { status: 200, body: { data, next_cursor: null } };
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
  return page.getByRole("region", { name: "Room rules" });
}

test.describe("realtime, room rules (spec 0044, AC-16)", () => {
  test("lists every rule and says what applies without one", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/realtime/room_rules", rules(chat, quiet));
    await page.goto(realtime);
    await hydrated(page);
    await expect(page).toHaveTitle("Realtime · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Realtime",
    );

    const s = section(page);
    await expect(
      s.getByText("Rooms no rule matches: signed in users may join and send."),
    ).toBeVisible();
    const row = s.getByRole("row", { name: /chat/ });
    await expect(row.getByRole("cell").nth(1)).toHaveText("users");
    await expect(row.getByRole("cell").nth(2)).toHaveText("label:staff");
    await expect(
      s.getByRole("row", { name: /doc\.team1/ }).getByText("Nobody"),
    ).toHaveCount(2);
    expect(
      api.sent("GET /v1/realtime/room_rules")[0]!.headers["orvano-project"],
    ).toBe(sampleProject.id);
  });

  // Reduced motion, as on every other axe test with a dialog: a dialog caught in its fade in has its
  // colours blended with the page behind, which axe reads as low contrast.
  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds nothing on the page, the rule dialog and the delete confirm in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set("GET /v1/realtime/room_rules", rules(chat, quiet));
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      await page.goto(realtime);
      await hydrated(page);
      const s = section(page);
      await expect(s.getByRole("row", { name: /chat/ })).toBeVisible();
      await axe(page);

      await s.getByRole("button", { name: "Add rule" }).click();
      const dialog = page.getByRole("dialog", { name: "Add room rule" });
      await expect(dialog).toBeVisible();
      await axe(page);
      await dialog.getByRole("button", { name: "Cancel" }).click();
      await expect(dialog).toBeHidden();

      await s.getByRole("button", { name: "Delete chat" }).click();
      const confirm = page.getByRole("dialog", {
        name: "Delete the chat rule?",
      });
      await expect(confirm).toBeVisible();
      await axe(page);
    });
  }

  test("adds a rule with the lists typed, and shows a taken prefix on its field", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/realtime/room_rules", rules(), rules(chat));
    api.set(
      "POST /v1/realtime/room_rules",
      problem(409, "realtime.room_rule_exists", "A rule exists."),
      { status: 201, body: chat },
    );
    await page.goto(realtime);
    await hydrated(page);
    await expect(section(page).getByText("No room rules yet")).toBeVisible();

    await section(page).getByRole("button", { name: "Add rule" }).click();
    const dialog = page.getByRole("dialog", { name: "Add room rule" });
    await expect(dialog.getByLabel("Who may join")).toHaveValue("users");
    await dialog.getByLabel("Prefix").fill("chat..x");
    await dialog.getByRole("button", { name: "Add rule" }).click();
    await expect(dialog.getByText(/Use \* or 1 to 8 parts/)).toBeVisible();
    expect(api.sent("POST /v1/realtime/room_rules")).toHaveLength(0);

    await dialog.getByLabel("Prefix").fill("chat");
    await dialog.getByLabel("Who may send").fill("label:staff, ");
    await dialog.getByRole("button", { name: "Add rule" }).click();
    await expect(
      dialog.getByText("This project already has a rule for this prefix."),
    ).toBeVisible();
    await expect(dialog.getByLabel("Prefix")).toBeFocused();

    await dialog.getByRole("button", { name: "Add rule" }).click();
    await expect(dialog).toBeHidden();
    const sent = api.sent("POST /v1/realtime/room_rules");
    expect(sent[1]!.body).toEqual({
      prefix: "chat",
      join: ["users"],
      send: ["label:staff"],
    });
    await expect(
      section(page).getByRole("row", { name: /chat/ }),
    ).toBeVisible();
  });

  test("edits both lists, empties one, and deletes after a confirm", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/realtime/room_rules", rules(chat));
    api.set("PATCH /v1/realtime/room_rules/chat", {
      status: 200,
      body: { ...chat, send: [] },
    });
    api.set("DELETE /v1/realtime/room_rules/chat", { status: 204 });
    await page.goto(realtime);
    await hydrated(page);
    const s = section(page);

    await s.getByRole("button", { name: "Edit chat" }).click();
    const dialog = page.getByRole("dialog", { name: "Edit chat" });
    await expect(dialog.getByLabel("Prefix")).toHaveCount(0);
    await expect(dialog.getByLabel("Who may send")).toHaveValue("label:staff");
    await dialog.getByLabel("Who may send").fill("");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toBeHidden();
    expect(api.sent("PATCH /v1/realtime/room_rules/chat")[0]!.body).toEqual({
      join: ["users"],
      send: [],
    });

    await s.getByRole("button", { name: "Delete chat" }).click();
    const confirm = page.getByRole("dialog", { name: "Delete the chat rule?" });
    await expect(confirm).toContainText("Delete the chat rule?");
    api.set("GET /v1/realtime/room_rules", rules());
    await confirm.getByRole("button", { name: "Delete rule" }).click();
    await expect(confirm).toBeHidden();
    expect(api.sent("DELETE /v1/realtime/room_rules/chat")).toHaveLength(1);
    await expect(
      s.getByRole("heading", { name: "Room rules", exact: true }),
    ).toBeFocused();
  });

  test("a viewer reads the rules with no controls and passes axe", async ({
    page,
    api,
  }) => {
    await page.emulateMedia({ reducedMotion: "reduce" });
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/realtime/room_rules", rules(chat));
    await page.goto(realtime);
    await hydrated(page);
    const s = section(page);
    await expect(s.getByRole("row", { name: /chat/ })).toBeVisible();
    await expect(
      s.getByText("Developers and admins can change these rules.", {
        exact: false,
      }),
    ).toBeVisible();
    await expect(s.getByRole("button", { name: "Add rule" })).toHaveCount(0);
    await expect(s.getByRole("button", { name: "Edit chat" })).toHaveCount(0);
    await axe(page);
  });
});
