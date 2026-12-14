import { readFileSync } from "node:fs";
import { join } from "node:path";

import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";
import type { AgentToken, NewAgentToken } from "@orvano/management";

import { agentScopes } from "../src/ai/agents/agent-tokens";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

// Spec 0080, AC-9: the list moved from project Settings to the AI area's Agents tab.
const settings = projectPath("/project/ai/");
const token = "ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";

const live: AgentToken = {
  id: "agt_01jf8k2m4q0000000000000000",
  project_id: sampleProject.id,
  name: "Claude Code",
  scopes: ["database.read", "database.write", "storage.read", "admin"],
  dry_run_only: true,
  secret_hint: "cdef",
  status: "live",
  issued_by: { id: signedIn.account.id, name: "Ada Lovelace" },
  expires_at: "2026-12-09T18:00:00.000000Z",
  revoked_at: null,
  revoked_reason: null,
  last_used_at: null,
  created_at: "2026-12-09T10:00:00.000000Z",
  updated_at: "2026-12-09T10:00:00.000000Z",
  oauth_client: null,
};

const revoked: AgentToken = {
  ...live,
  id: "agt_01jf8k2m4q0000000000000001",
  name: "Old agent",
  scopes: ["database.read"],
  dry_run_only: false,
  status: "revoked",
  revoked_at: "2026-12-09T11:00:00.000000Z",
  revoked_reason: "issuer_signed_out",
};

const created: NewAgentToken = { ...live, token };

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
  return page.getByRole("region", { name: "Connected agents" });
}

test.describe("AI area, connected agents", () => {
  test("lists tokens with the project header, the masked token, the badges and the issuer", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_tokens", { status: 200, body: listPage([live]) });
    await page.goto(settings);
    const row = section(page).getByRole("row", { name: /Claude Code/ });
    await expect(row.getByText("ora_…cdef")).toBeVisible();
    await expect(row.getByText("Admin", { exact: true })).toBeVisible();
    await expect(row.getByText("Dry run only")).toBeVisible();
    await expect(row.getByText("database.read", { exact: true })).toBeVisible();
    await expect(row.getByText("+1")).toBeVisible();
    await expect(row.getByText("Ada Lovelace")).toBeVisible();
    await expect(
      section(page).getByText("Last used is updated at most every 5 minutes."),
    ).toBeVisible();
    expect(api.sent("GET /v1/agent_tokens")[0].headers["orvano-project"]).toBe(
      sampleProject.id,
    );
  });

  test("the Source column says where each token came from (spec 0063, AC-23)", async ({
    page,
    api,
  }) => {
    const signedInByApp: AgentToken = {
      ...live,
      id: "agt_01jf8k2m4q0000000000000002",
      name: "Cursor",
      oauth_client: {
        id: "oac_01jf8k2m4q0000000000000000",
        client_id: "https://tools.example.org/oauth/client.json",
        name: "Example <i>tool</i>",
      },
    };
    const clientGone: AgentToken = {
      ...live,
      id: "agt_01jf8k2m4q0000000000000003",
      name: "Old app",
      oauth_client: {
        id: "oac_01jf8k2m4q0000000000000001",
        client_id: null,
        name: null,
      },
    };
    const reused: AgentToken = {
      ...revoked,
      id: "agt_01jf8k2m4q0000000000000004",
      name: "Reused",
      revoked_reason: "oauth_code_reused",
      oauth_client: signedInByApp.oauth_client,
    };
    const local: AgentToken = {
      ...live,
      id: "agt_01jf8k2m4q0000000000000005",
      name: "Cursor (orvano mcp)",
    };
    api.set("GET /v1/agent_tokens", {
      status: 200,
      body: listPage([live, signedInByApp, clientGone, reused, local]),
    });
    await page.goto(settings);
    await hydrated(page);

    await expect(
      section(page).getByRole("columnheader", { name: "Source" }),
    ).toBeVisible();
    await expect(
      section(page)
        .getByRole("row", { name: /Claude Code/ })
        .getByText("Console or CLI"),
    ).toBeVisible();
    // Spec 0080, AC-9: a local orvano mcp session names its editor.
    await expect(
      section(page)
        .getByRole("row", { name: /Cursor \(orvano mcp\)/ })
        .getByText("Local: Cursor", { exact: true }),
    ).toBeVisible();
    const app = section(page)
      .getByRole("row", { name: /Cursor/ })
      .filter({ hasText: "OAuth" });
    // The client's name is its own text, shown as text; its ID is in the tooltip and to screen readers.
    const source = app.getByRole("button", {
      name: /OAuth: Example <i>tool<\/i>/,
    });
    await expect(source).toBeVisible();
    await expect(source).toHaveAccessibleName(
      "OAuth: Example <i>tool</i>, client ID https://tools.example.org/oauth/client.json",
    );
    await source.focus();
    await expect(page.getByRole("tooltip")).toContainText(
      "https://tools.example.org/oauth/client.json",
    );
    const gone = section(page).getByRole("row", { name: /Old app/ });
    await expect(gone.getByText("Client removed")).toBeVisible();
    await expect(
      section(page)
        .getByRole("row", { name: /Reused/ })
        .getByText("Ended because its sign in code was used twice"),
    ).toBeVisible();
    // The tooltip is still open: let its fade in finish, or axe measures contrast on a half transparent box.
    await page.waitForFunction(() =>
      document.getAnimations().every((a) => a.playState !== "running"),
    );
    await axe(page);
  });

  test("the empty state points at the card above and at issuing by hand", async ({
    page,
  }) => {
    await page.goto(settings);
    await expect(
      section(page).getByText(
        "No agents yet. Connect your editor with the command above, or issue a token by hand.",
      ),
    ).toBeVisible();
  });

  test("the switch asks for ended tokens too, which say why and have no revoke", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/agent_tokens",
      { status: 200, body: listPage([live]) },
      { status: 200, body: listPage([live, revoked]) },
    );
    await page.goto(settings);
    await hydrated(page);
    await section(page).getByLabel("Show revoked and expired").click();
    const row = section(page).getByRole("row", { name: /Old agent/ });
    await expect(row.getByText("Revoked", { exact: true })).toBeVisible();
    await expect(
      row.getByText("Ended when the issuer signed out everywhere"),
    ).toBeVisible();
    await expect(row.getByRole("button", { name: /Revoke/ })).toHaveCount(0);
    await expect
      .poll(() => api.sent("GET /v1/agent_tokens").at(-1)?.search)
      .toContain("status=all");
  });

  test("issues a token with 8 hours chosen first and shows it once", async ({
    page,
    api,
  }) => {
    api.set("POST /v1/agent_tokens", { status: 201, body: created });
    await page.goto(settings);
    await hydrated(page);
    await section(page)
      .getByRole("button", { name: "Issue agent token" })
      .click();
    const dialog = page.getByRole("dialog", { name: "Issue agent token" });
    await expect(dialog.getByRole("radio", { name: "8 hours" })).toBeChecked();
    await expect(
      dialog.getByText("Skips every table permission rule."),
    ).toBeVisible();
    await dialog.getByLabel("Name").fill("Claude Code");
    await dialog.getByRole("button", { name: "Select all" }).click();
    await expect(
      dialog.getByRole("checkbox", { name: "Admin (admin)" }),
    ).not.toBeChecked();
    await dialog.getByRole("radio", { name: "24 hours" }).check();
    await dialog.getByRole("switch", { name: "Dry run only" }).click();
    await dialog.getByRole("button", { name: "Issue token" }).click();

    const shown = page.getByRole("dialog", { name: "Your new agent token" });
    await expect(shown.getByLabel("Agent token")).toHaveValue(token);
    await expect(
      shown.getByText(
        "This is the only time this token is shown. Store it somewhere safe.",
      ),
    ).toBeVisible();
    expect(api.sent("POST /v1/agent_tokens")[0].body).toEqual({
      name: "Claude Code",
      scopes: agentScopes.filter((s) => s !== "admin"),
      expires_in_seconds: 86400,
      dry_run_only: true,
    });

    await page.keyboard.press("Escape");
    await expect(shown).toBeVisible();
    await shown.getByRole("button", { name: "Done" }).click();
    await expect(shown).toHaveCount(0);
    await expect(page.getByText(token)).toHaveCount(0);
    expect(
      await page.evaluate(
        () =>
          JSON.stringify({ ...localStorage }) +
          JSON.stringify({ ...sessionStorage }),
      ),
    ).not.toContain(token);
  });

  test("no scope is refused before any call, and the limit shows in the dialog", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/agent_tokens",
      problem(
        409,
        "agent_token.limit_reached",
        "The project already holds 100 live agent tokens, the most this instance allows.",
      ),
    );
    await page.goto(settings);
    await hydrated(page);
    await section(page)
      .getByRole("button", { name: "Issue agent token" })
      .click();
    const dialog = page.getByRole("dialog", { name: "Issue agent token" });
    await dialog.getByLabel("Name").fill("Claude Code");
    await dialog.getByRole("button", { name: "Issue token" }).click();
    await expect(dialog.getByText("Choose at least one scope.")).toBeVisible();
    expect(api.sent("POST /v1/agent_tokens")).toHaveLength(0);

    await dialog.getByRole("checkbox", { name: "Admin (admin)" }).click();
    await dialog.getByRole("button", { name: "Issue token" }).click();
    await expect(
      dialog.getByRole("alert").filter({ hasText: "100 live agent tokens" }),
    ).toBeVisible();
    expect(
      (api.sent("POST /v1/agent_tokens")[0].body as { scopes: string[] })
        .scopes,
    ).toEqual(["admin"]);
  });

  test("revokes a token after a confirm that names it", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/agent_tokens",
      { status: 200, body: listPage([live]) },
      { status: 200, body: listPage([]) },
    );
    api.set(`DELETE /v1/agent_tokens/${live.id}`, { status: 204 });
    await page.goto(settings);
    await hydrated(page);
    await section(page)
      .getByRole("button", { name: "Revoke Claude Code" })
      .click();
    const dialog = page.getByRole("dialog", { name: "Revoke Claude Code?" });
    await expect(
      dialog.getByText("The agent's next call fails.", { exact: false }),
    ).toBeVisible();
    await dialog.getByRole("button", { name: "Revoke token" }).click();
    await expect(
      section(page).getByText("No agents yet.", { exact: false }),
    ).toBeVisible();
    expect(api.sent(`DELETE /v1/agent_tokens/${live.id}`)).toHaveLength(1);
  });

  test("every row links to its Activity, filtered to the token (spec 0080, AC-9)", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_tokens", { status: 200, body: listPage([live]) });
    await page.goto(settings);
    const link = section(page).getByRole("link", {
      name: "Activity of Claude Code",
    });
    await expect(link).toHaveAttribute(
      "href",
      `/console/project/ai/activity/?project=${sampleProject.id}&agent=${live.id}`,
    );
  });

  test("a developer issues and revokes and sees the Activity link", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "developer" },
    });
    api.set("GET /v1/agent_tokens", { status: 200, body: listPage([live]) });
    await page.goto(settings);
    await expect(
      section(page).getByRole("button", { name: "Revoke Claude Code" }),
    ).toBeVisible();
    await expect(
      section(page).getByRole("link", { name: "Activity of Claude Code" }),
    ).toBeVisible();
  });

  test("a viewer sees the tokens and the switch but no controls", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/agent_tokens", { status: 200, body: listPage([live]) });
    await page.goto(settings);
    await expect(
      section(page).getByRole("row", { name: /Claude Code/ }),
    ).toBeVisible();
    await expect(
      section(page).getByLabel("Show revoked and expired"),
    ).toBeVisible();
    await expect(
      section(page).getByRole("button", { name: /Issue|Revoke/ }),
    ).toHaveCount(0);
    // Spec 0080, AC-16: every role reads the activity.
    await expect(
      section(page).getByRole("link", { name: "Activity of Claude Code" }),
    ).toBeVisible();
  });

  test("the scope list equals the contract's enum", () => {
    const contract = JSON.parse(
      readFileSync(
        join(import.meta.dirname, "..", "..", "contract", "openapi.json"),
        "utf8",
      ),
    ) as {
      components: {
        schemas: Record<
          string,
          { properties: Record<string, { items: { enum: string[] } }> }
        >;
      };
    };
    expect([...agentScopes]).toEqual(
      contract.components.schemas.CreateAgentTokenRequest!.properties.scopes!
        .items.enum,
    );
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds nothing on the agent tokens section and its dialog in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_tokens", {
      status: 200,
      body: listPage([live, revoked]),
    });
    api.set("POST /v1/agent_tokens", { status: 201, body: created });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    await page.goto(settings);
    await hydrated(page);
    await axe(page);
    await section(page)
      .getByRole("button", { name: "Issue agent token" })
      .click();
    const dialog = page.getByRole("dialog", { name: "Issue agent token" });
    await expect(dialog).toBeVisible();
    await axe(page);
    await dialog.getByLabel("Name").fill("Claude Code");
    await dialog.getByRole("checkbox", { name: /database\.read/ }).click();
    await dialog.getByRole("button", { name: "Issue token" }).click();
    await expect(
      page.getByRole("dialog", { name: "Your new agent token" }),
    ).toBeVisible();
    await axe(page);
  });
}
