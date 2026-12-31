import { readFileSync } from "node:fs";
import { join } from "node:path";

import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";
import type { AgentActivity, AgentToken, AuditEvent } from "@orvano/management";

import { docsExample, editors, initCommand } from "../src/ai/setup/snippets";

import {
  expect,
  page as listPage,
  problem,
  sampleMcpSetup,
  sampleProject,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, path, projectPath } from "./helpers";

/** The AI area (spec 0080, AC-8 to AC-18). */
const agentsPath = projectPath("/project/ai/");
const activityPath = (query = "") =>
  `${projectPath("/project/ai/activity/")}${query}`;
const setupPath = projectPath("/project/ai/setup/");
/** The card's first command for the sample project (spec 0080, follow up). */
const initText = `orvano init --agent --url https://orvano.example.com --project ${sampleProject.id}`;

const token: AgentToken = {
  id: "agt_01jf8k2m4q0000000000000000",
  project_id: sampleProject.id,
  name: "Claude Code",
  scopes: ["database.read", "database.write"],
  dry_run_only: false,
  secret_hint: "cdef",
  status: "live",
  issued_by: { id: signedIn.account.id, name: "Ada Lovelace" },
  expires_at: "2026-12-30T18:00:00.000000Z",
  revoked_at: null,
  revoked_reason: null,
  last_used_at: null,
  created_at: "2026-12-09T10:00:00.000000Z",
  updated_at: "2026-12-09T10:00:00.000000Z",
  oauth_client: null,
};

function entry(n: number, extra: Partial<AgentActivity> = {}): AgentActivity {
  return {
    id: `aud_01jf8k2m4q00000000000000${String(n).padStart(2, "0")}`,
    occurred_at: `2026-12-10T10:${String(59 - n).padStart(2, "0")}:00.000000Z`,
    agent: { id: token.id, name: "Claude Code" },
    mcp_tool: "create_bucket",
    action: "bucket.created",
    target: { type: "bucket", id: "bkt_01jf8k2m4q0000000000000000" },
    diff: { before: null, after: { name: "photos", public: false } },
    request_id: "req_01jf8k2m4q0000000000000000",
    ...extra,
  };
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

function strip(page: Page) {
  return page.getByRole("navigation", { name: "AI pages" });
}

test.describe("the AI area's tabs (AC-8, AC-10)", () => {
  test("the AI item opens Agents, and the strip joins the four tabs in order", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/logs/"));
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Project" })
      .getByRole("link", { name: /^AI/ })
      .click();
    await expect(page).toHaveURL(/\/console\/project\/ai\/\?project=prj_/);
    await expect(page).toHaveTitle("AI agents · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("AI");
    await expect(strip(page).getByRole("link")).toHaveText([
      "Agents",
      "Activity",
      "Approvals",
      "Setup",
    ]);
    await expect(
      strip(page).getByRole("link", { name: "Agents" }),
    ).toHaveAttribute("aria-current", "page");

    for (const [tab, title] of [
      ["Activity", "Agent activity"],
      ["Approvals", "Approvals"],
      ["Setup", "MCP setup"],
    ] as const) {
      await strip(page).getByRole("link", { name: tab }).click();
      await expect(page).toHaveTitle(`${title} · Orvano`);
      await expect(
        strip(page).getByRole("link", { name: tab }),
      ).toHaveAttribute("aria-current", "page");
      // The AI item stays current on every tab.
      await expect(
        page
          .getByRole("navigation", { name: "Project" })
          .getByRole("link", { name: /^AI/ }),
      ).toHaveAttribute("aria-current", "page");
      await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
    }
  });

  test("the old Settings address sends you to Agents with the same query", async ({
    page,
  }) => {
    await page.goto(projectPath("/project/settings/agent-tokens/"));
    await expect(page).toHaveURL(
      new RegExp(`/console/project/ai/\\?project=${sampleProject.id}$`),
    );
    await expect(
      page.getByRole("region", { name: "Connected agents" }),
    ).toBeVisible();
    // The Settings panel no longer lists it.
    await page.goto(projectPath("/project/settings/"));
    await hydrated(page);
    await expect(
      page
        .getByRole("navigation", { name: "Settings" })
        .getByRole("link", { name: "Agent tokens" }),
    ).toHaveCount(0);
  });
});

test.describe("Connect your AI (AC-11)", () => {
  function card(page: Page) {
    return page.getByRole("region", { name: "Connect your AI" });
  }

  test("leads with orvano init for this server and project, then the Claude Code command by hand, and Copy says Copied", async ({
    page,
  }) => {
    await page.goto(agentsPath);
    await hydrated(page);
    await expect(
      card(page).getByText(
        "It links the folder to this project, writes the MCP settings for each editor it finds there and installs the Orvano skills.",
        { exact: false },
      ),
    ).toBeVisible();
    const blocks = card(page).getByRole("region");
    await expect(blocks).toHaveText([
      initText,
      "claude mcp add --transport http orvano https://orvano.example.com/mcp",
    ]);
    await expect(
      card(page).getByRole("region", { name: "Setup command" }),
    ).toHaveText(initText);
    await expect(
      card(page).getByRole("heading", {
        name: "Or add it to Claude Code by hand",
      }),
    ).toBeVisible();
    await expect(
      card(page).getByText(
        "When your browser opens, sign in and choose this project",
        {
          exact: false,
        },
      ),
    ).toBeVisible();
    await expect(
      card(page).getByRole("region", { name: "Claude Code command" }),
    ).toHaveText(
      "claude mcp add --transport http orvano https://orvano.example.com/mcp",
    );
    await card(page)
      .getByRole("button", { name: "Copy setup command" })
      .click();
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(
      initText,
    );
    await card(page)
      .getByRole("button", { name: "Copy claude code command" })
      .click();
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(
      "claude mcp add --transport http orvano https://orvano.example.com/mcp",
    );
    await expect(
      page.getByRole("status").filter({ hasText: "Copied" }),
    ).toHaveCount(1);
    await card(page)
      .getByRole("link", { name: "See the setup for your editor" })
      .click();
    await expect(page).toHaveURL(
      /\/console\/project\/ai\/setup\/\?project=prj_/,
    );
  });

  test("without browser sign in it shows the orvano mcp command", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/mcp_setup", {
      status: 200,
      body: { ...sampleMcpSetup, oauth_enabled: false },
    });
    await page.goto(agentsPath);
    await expect(
      card(page).getByText("It signs in with your CLI login."),
    ).toBeVisible();
    await expect(
      card(page).getByRole("region", { name: "Setup command" }),
    ).toHaveText(initText);
    await expect(
      card(page).getByRole("region", { name: "Claude Code command" }),
    ).toHaveText("claude mcp add orvano -- orvano mcp");
  });

  test("with MCP off it says so and shows no command", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/mcp_setup", {
      status: 200,
      body: { ...sampleMcpSetup, enabled: false, oauth_enabled: false },
    });
    await page.goto(agentsPath);
    await expect(
      card(page).getByText("The MCP server is turned off on this instance.", {
        exact: false,
      }),
    ).toBeVisible();
    await expect(card(page).getByRole("region")).toHaveCount(0);
  });

  test("without a clipboard the command is selected with a hint", async ({
    page,
  }) => {
    await page.addInitScript(() => {
      Object.defineProperty(navigator, "clipboard", {
        value: undefined,
        configurable: true,
      });
    });
    await page.goto(agentsPath);
    await hydrated(page);
    await card(page)
      .getByRole("button", { name: "Copy setup command" })
      .click();
    await expect(
      page
        .getByRole("status")
        .filter({ hasText: "Press Ctrl+C or ⌘C to copy" }),
    ).toHaveCount(1);
    expect(await page.evaluate(() => window.getSelection()?.toString())).toBe(
      initText,
    );
  });

  test("a failed read offers Try again", async ({ page, api }) => {
    // The top bar reads it too, so it fails until the button is there.
    api.set(
      "GET /v1/mcp_setup",
      problem(503, "internal.unavailable", "The server is busy."),
    );
    await page.goto(agentsPath);
    const again = card(page).getByRole("button", { name: "Try again" });
    await expect(again).toBeVisible();
    api.set("GET /v1/mcp_setup", { status: 200, body: sampleMcpSetup });
    await again.click();
    await expect(
      card(page).getByRole("region", { name: "Setup command" }),
    ).toBeVisible();
  });
});

test.describe("the activity timeline (AC-12 to AC-14)", () => {
  test("lists changes with the agent, the tag, the action and the target", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_activity", {
      status: 200,
      body: listPage([
        entry(1),
        entry(2, { mcp_tool: null, action: "bucket.updated" }),
      ]),
    });
    await page.goto(activityPath());
    await hydrated(page);
    const table = page.getByRole("table", { name: /Changes agents made/ });
    const first = table.getByRole("row", { name: /bucket\.created/ });
    await expect(first.getByText("Claude Code")).toBeVisible();
    await expect(first.getByText("via MCP")).toBeVisible();
    await expect(
      table.getByRole("row", { name: /bucket\.updated/ }).getByText("via API"),
    ).toBeVisible();
    await expect(
      first.getByText("bucket bkt_01jf8k2m4q0000000000000000"),
    ).toBeVisible();

    const sent = api.sent("GET /v1/agent_activity")[0]!;
    const query = new URLSearchParams(sent.search);
    expect(query.get("limit")).toBe("50");
    expect(sent.headers["orvano-project"]).toBe(sampleProject.id);
    // The default range is seven days back from the browser clock.
    const from = Date.parse(query.get("occurred_from")!);
    expect(Date.now() - from).toBeGreaterThan(7 * 24 * 3600_000 - 60_000);
    expect(Date.now() - from).toBeLessThan(7 * 24 * 3600_000 + 60_000);
  });

  test("filters live in the address and go to the API", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_tokens", { status: 200, body: listPage([token]) });
    await page.goto(activityPath());
    await hydrated(page);

    await page.getByLabel("Way in", { exact: true }).click();
    await page.getByRole("option", { name: "Through MCP" }).click();
    await expect(page).toHaveURL(/[?&]via=mcp/);
    await page.getByLabel("Time range", { exact: true }).click();
    await page.getByRole("option", { name: "Last 30 days" }).click();
    await expect(page).toHaveURL(/[?&]range=30d/);
    await page.getByLabel("Agent", { exact: true }).click();
    await page.getByRole("option", { name: "Claude Code" }).click();
    await expect(page).toHaveURL(new RegExp(`[?&]agent=${token.id}`));

    await expect
      .poll(() => {
        const last = api.sent("GET /v1/agent_activity").at(-1)!;
        return new URLSearchParams(last.search).get("agent_token_id");
      })
      .toBe(token.id);
    const last = new URLSearchParams(
      api.sent("GET /v1/agent_activity").at(-1)!.search,
    );
    expect(last.get("via")).toBe("mcp");
    const from = Date.parse(last.get("occurred_from")!);
    expect(Date.now() - from).toBeGreaterThan(30 * 24 * 3600_000 - 60_000);

    // The token list for the select reads every status.
    const choices = new URLSearchParams(
      api.sent("GET /v1/agent_tokens")[0]!.search,
    );
    expect(choices.get("status")).toBe("all");
  });

  test("a value the page cannot read is dropped with a notice, and an unknown agent ID stays a choice", async ({
    page,
    api,
  }) => {
    const other = "agt_01jf8k2m4q0000000000000099";
    await page.goto(activityPath(`&via=email&range=1y&agent=${other}`));
    await hydrated(page);
    await expect(
      page.getByText(
        'The page address had a filter the page cannot use (the via value "email", the time range "1y"), so it was left out.',
      ),
    ).toBeVisible();
    await expect(page.getByLabel("Agent", { exact: true })).toHaveText(other);
    const query = new URLSearchParams(
      api.sent("GET /v1/agent_activity")[0]!.search,
    );
    expect(query.get("agent_token_id")).toBe(other);
    expect(query.get("via")).toBeNull();
  });

  test("Load more asks for the next page with the same filters and range", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/agent_activity",
      { status: 200, body: listPage([entry(1)], "cursor-2") },
      {
        status: 200,
        body: listPage([entry(2, { action: "bucket.deleted" })]),
      },
    );
    await page.goto(activityPath("&via=api"));
    await hydrated(page);
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(
      page.getByRole("cell", { name: "bucket.deleted", exact: true }),
    ).toBeVisible();
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    const [one, two] = api
      .sent("GET /v1/agent_activity")
      .map((r) => new URLSearchParams(r.search));
    expect(two!.get("cursor")).toBe("cursor-2");
    expect(two!.get("via")).toBe("api");
    expect(two!.get("occurred_from")).toBe(one!.get("occurred_from"));
  });

  test("empty and filtered empty lists say what to do", async ({ page }) => {
    await page.goto(activityPath());
    await expect(
      page.getByRole("heading", { name: "No agent activity", exact: true }),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "Connect your AI" }),
    ).toHaveAttribute(
      "href",
      `/console/project/ai/setup/?project=${sampleProject.id}`,
    );

    await page.goto(activityPath("&via=mcp"));
    await expect(
      page.getByRole("heading", {
        name: "No agent activity matches these filters.",
      }),
    ).toBeVisible();
    await page.getByRole("button", { name: "Clear filters" }).click();
    await expect(page).not.toHaveURL(/via=/);
  });

  test("Details opens the sheet with the tool, the diff and Open in Logs, and focus comes back", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_activity", {
      status: 200,
      body: listPage([
        entry(1),
        entry(2, {
          action: "approval.requested",
          mcp_tool: "apply_migration",
          diff: null,
        }),
      ]),
    });
    await page.goto(activityPath());
    await hydrated(page);
    const details = page.getByRole("button", {
      name: "Details of bucket.created",
    });
    await details.click();
    const sheet = page.getByRole("dialog", { name: "Agent activity" });
    await expect(
      sheet.getByText("create_bucket", { exact: true }),
    ).toBeVisible();
    await expect(sheet.getByText("via MCP")).toBeVisible();
    await expect(
      sheet.getByRole("heading", { name: "Created with" }),
    ).toBeVisible();
    await expect(
      sheet.getByRole("link", { name: "Open in Logs" }),
    ).toHaveAttribute(
      "href",
      `/console/project/logs/?project=${sampleProject.id}&request_id=req_01jf8k2m4q0000000000000000`,
    );
    await page.keyboard.press("Escape");
    await expect(details).toBeFocused();

    await page
      .getByRole("button", { name: "Details of approval.requested" })
      .click();
    await expect(
      page
        .getByRole("dialog")
        .getByText("This change has no recorded diff.", { exact: true }),
    ).toBeVisible();
    await expect(
      page.getByRole("dialog").getByRole("link", { name: "Open Approvals" }),
    ).toHaveAttribute(
      "href",
      `/console/project/ai/approvals/?project=${sampleProject.id}`,
    );
  });

  test("a viewer reads the timeline too", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/agent_activity", {
      status: 200,
      body: listPage([entry(1, { diff: null })]),
    });
    await page.goto(activityPath());
    await expect(
      page.getByRole("cell", { name: "bucket.created", exact: true }),
    ).toBeVisible();
  });
});

test.describe("the tag on the Audit log (AC-13)", () => {
  test("an agent row shows via MCP in the table and the tool in the sheet's Via row", async ({
    page,
    api,
  }) => {
    const agentRow: AuditEvent = {
      id: "aud_01jf8k2m4q0000000000000001",
      occurred_at: "2026-12-10T10:00:00.000000Z",
      actor: { type: "agent", id: token.id, name: "Claude Code" },
      action: "bucket.created",
      target: { type: "bucket", id: "bkt_01jf8k2m4q0000000000000000" },
      organization_id: "org_01jf8k2m4q0000000000000000",
      project_id: sampleProject.id,
      diff: null,
      ip: null,
      request_id: null,
      mcp_tool: "create_bucket",
    };
    const personRow: AuditEvent = {
      ...agentRow,
      id: "aud_01jf8k2m4q0000000000000002",
      actor: { type: "account", id: signedIn.account.id, name: "Ada" },
      action: "project.renamed",
      mcp_tool: null,
    };
    api.set("GET /v1/audit_events", {
      status: 200,
      body: listPage([agentRow, personRow]),
    });
    await page.goto(path("/audit-log/"));
    await hydrated(page);
    await expect(
      page.getByRole("row", { name: /bucket\.created/ }).getByText("via MCP"),
    ).toBeVisible();
    await expect(
      page
        .getByRole("row", { name: /project\.renamed/ })
        .getByText(/via (MCP|API)/),
    ).toHaveCount(0);
    await page.getByRole("link", { name: "bucket.created" }).click();
    const sheet = page.getByRole("dialog", { name: "Audit event" });
    await expect(sheet.getByText("Via", { exact: true })).toBeVisible();
    await expect(sheet.getByText("create_bucket")).toBeVisible();
  });
});

test.describe("Setup (AC-15)", () => {
  test("every editor has its tab, with browser sign in where the docs give one", async ({
    page,
  }) => {
    await page.goto(setupPath);
    await hydrated(page);
    const tabs = page
      .getByRole("tablist", { name: "Editors" })
      .getByRole("tab");
    await expect(tabs).toHaveText(editors.map((e) => e.name));

    const claude = page.getByRole("tabpanel", { name: "Claude Code" });
    await expect(claude.getByRole("heading", { level: 3 })).toHaveText([
      "Set up with orvano init",
      "Sign in with your browser",
      "Local, with orvano mcp",
    ]);
    await expect(
      claude.getByRole("region", { name: "Claude Code init command" }),
    ).toHaveText(
      `orvano init --agent --editor claude --url https://orvano.example.com --project ${sampleProject.id}`,
    );
    await expect(
      claude.getByText("writes .mcp.json and installs the Orvano skills", {
        exact: false,
      }),
    ).toBeVisible();

    await page.getByRole("tab", { name: "Cursor" }).click();
    await expect(
      page.getByRole("region", { name: "Cursor init command" }),
    ).toHaveText(
      `orvano init --agent --editor cursor --url https://orvano.example.com --project ${sampleProject.id}`,
    );
    await expect(
      page.getByText("writes .cursor/mcp.json and installs", { exact: false }),
    ).toBeVisible();

    await page.getByRole("tab", { name: "VS Code" }).click();
    await expect(
      page.getByRole("region", { name: "VS Code init command" }),
    ).toContainText("--editor copilot");
    await expect(
      page.getByRole("region", { name: "VS Code sign in configuration" }),
    ).toContainText('"type": "http"');
    await page.getByRole("tab", { name: "Codex" }).click();
    await expect(
      page.getByRole("region", { name: "Codex init command" }),
    ).toContainText("--editor codex");

    await page.getByRole("tab", { name: "Windsurf" }).click();
    const windsurf = page.getByRole("tabpanel", { name: "Windsurf" });
    await expect(windsurf.getByRole("heading", { level: 3 })).toHaveText([
      "Local, with orvano mcp",
      "Add the skills",
    ]);
    await expect(
      windsurf.getByRole("region", { name: "Windsurf skills command" }),
    ).toHaveText("orvano skills install --agent windsurf");
    await expect(windsurf.getByText("orvano init --agent")).toHaveCount(0);

    await page.getByRole("tab", { name: "Claude Desktop" }).click();
    await expect(
      page.getByRole("region", { name: "Claude Desktop init command" }),
    ).toHaveCount(0);
    await expect(
      page.getByText(
        "Claude Desktop reads the Orvano skills through the MCP server's get_skill tool",
        { exact: false },
      ),
    ).toBeVisible();
    const desktop = page.getByRole("region", {
      name: "Claude Desktop configuration",
    });
    await expect(desktop).toContainText(sampleProject.id);
    await expect(desktop).toContainText('"https://orvano.example.com"');
    await expect(
      page.getByText("This editor connects with orvano mcp here", {
        exact: false,
      }),
    ).toBeVisible();
  });

  test("without browser sign in only the local setup shows; with MCP off, the note", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/mcp_setup", {
      status: 200,
      body: { ...sampleMcpSetup, oauth_enabled: false },
    });
    await page.goto(setupPath);
    await expect(
      page.getByRole("region", { name: "Claude Code local command" }),
    ).toBeVisible();
    // The init step leads whether or not the server offers browser sign in (spec 0080, follow up).
    await expect(
      page
        .getByRole("tabpanel", { name: "Claude Code" })
        .getByRole("heading", { level: 3 }),
    ).toHaveText(["Set up with orvano init", "Local, with orvano mcp"]);
    await expect(
      page.getByRole("heading", { name: "Sign in with your browser" }),
    ).toHaveCount(0);

    api.set("GET /v1/mcp_setup", {
      status: 200,
      body: { ...sampleMcpSetup, enabled: false, oauth_enabled: false },
    });
    await page.reload();
    await expect(
      page.getByText("The MCP server is turned off on this instance.", {
        exact: false,
      }),
    ).toBeVisible();
    await expect(page.getByRole("tablist")).toHaveCount(0);
  });

  test("every snippet is the docs' own text, so the two cannot drift", () => {
    const docs = (name: string) =>
      readFileSync(
        join(
          import.meta.dirname,
          "..",
          "..",
          "website",
          "src",
          "content",
          "docs",
          "docs",
          "start",
          name,
        ),
        "utf8",
      );
    const remote = docs("mcp-oauth.mdx");
    const local = docs("local-mcp.mdx");
    const aiArea = docs("ai-console.mdx");
    const skills = docs("skills.mdx");
    const init = readFileSync(
      join(
        import.meta.dirname,
        "..",
        "..",
        "website",
        "src",
        "content",
        "docs",
        "docs",
        "cli",
        "init.mdx",
      ),
      "utf8",
    );
    expect(aiArea, "the card's init command").toContain(
      initCommand(docsExample),
    );
    expect(aiArea, "a Setup tab's init command").toContain(
      initCommand(docsExample, "cursor"),
    );
    for (const editor of editors) {
      if (editor.remote) {
        expect(remote, `${editor.name} sign in`).toContain(
          editor.remote.text(docsExample),
        );
      }
      expect(local, `${editor.name} local`).toContain(
        editor.local.text(docsExample),
      );
      if (editor.init) {
        expect(init, `${editor.name} --editor`).toContain(
          `\`${editor.init.flag}\``,
        );
        expect(init, `${editor.name} settings file`).toContain(
          `\`${editor.init.file}\``,
        );
      }
      if (editor.skills) {
        expect(skills, `${editor.name} skills`).toContain(
          editor.skills.text(docsExample),
        );
      }
    }
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`axe finds nothing on the four AI tabs in ${colorScheme}`, async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_tokens", { status: 200, body: listPage([token]) });
    api.set("GET /v1/agent_activity", {
      status: 200,
      body: listPage([entry(1), entry(2, { mcp_tool: null })]),
    });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });

    await page.goto(agentsPath);
    await hydrated(page);
    await axe(page);

    await page.goto(activityPath());
    await hydrated(page);
    await axe(page);
    await page
      .getByRole("button", { name: "Details of bucket.created" })
      .first()
      .click();
    await expect(
      page.getByRole("dialog", { name: "Agent activity" }),
    ).toBeVisible();
    await axe(page);
    await page.keyboard.press("Escape");

    await page.goto(projectPath("/project/ai/approvals/"));
    await hydrated(page);
    await axe(page);

    await page.goto(setupPath);
    await hydrated(page);
    await axe(page);
    await page.getByRole("tab", { name: "Windsurf" }).click();
    await expect(
      page.getByRole("region", { name: "Windsurf skills command" }),
    ).toBeVisible();
    await axe(page);
  });
}

test.describe("the Beta tier edges (spec 0080)", () => {
  // covers: AC-9
  test("the Source column names a local session even when the CLI had no editor name, and OAuth wins over the ending", async ({
    page,
    api,
  }) => {
    // `orvano mcp` with no client name calls its token exactly "orvano mcp" (SessionToken.DefaultName).
    const bare: AgentToken = {
      ...token,
      id: "agt_01jf8k2m4q0000000000000010",
      name: "orvano mcp",
    };
    const appNamedLikeLocal: AgentToken = {
      ...token,
      id: "agt_01jf8k2m4q0000000000000011",
      name: "Zed (orvano mcp)",
      oauth_client: {
        id: "oac_01jf8k2m4q0000000000000000",
        client_id: "https://zed.example.org/client.json",
        name: "Zed",
      },
    };
    api.set("GET /v1/agent_tokens", {
      status: 200,
      body: listPage([bare, appNamedLikeLocal]),
    });
    await page.goto(agentsPath);
    await hydrated(page);
    const list = page.getByRole("table", {
      name: "Agents connected to this project",
    });

    await expect(
      list
        .getByRole("row", { name: /^orvano mcp/ })
        .getByText("Local: orvano mcp", { exact: true }),
    ).toBeVisible();
    const app = list.getByRole("row", { name: /Zed \(orvano mcp\)/ });
    await expect(app.getByText("OAuth: Zed")).toBeVisible();
    await expect(app.getByText(/^Local:/)).toHaveCount(0);
  });

  // covers: AC-12
  test("Refresh reads the list again from a new clock reading, and the target keeps its full text as a title", async ({
    page,
    api,
  }) => {
    await page.clock.install({ time: new Date("2026-12-10T12:00:00Z") });
    const longTarget = `bkt_${"0".repeat(26)}`;
    api.set("GET /v1/agent_activity", {
      status: 200,
      body: listPage([
        entry(1, { target: { type: "bucket", id: longTarget } }),
      ]),
    });
    await page.goto(activityPath());
    await hydrated(page);
    await expect(
      page
        .getByRole("cell", { name: `bucket ${longTarget}` })
        .locator("[title]"),
    ).toHaveAttribute("title", `bucket ${longTarget}`);
    const first = new URLSearchParams(
      api.sent("GET /v1/agent_activity")[0]!.search,
    ).get("occurred_from")!;
    // The installed clock runs on, so a slow page may ask a few seconds later.
    expect(first).toMatch(/^2026-12-03T12:00:\d\dZ$/);

    await page.clock.fastForward("10:00");
    await page.getByRole("button", { name: "Refresh" }).click();
    await expect
      .poll(() => api.sent("GET /v1/agent_activity").length)
      .toBeGreaterThan(1);
    const again = new URLSearchParams(
      api.sent("GET /v1/agent_activity").at(-1)!.search,
    ).get("occurred_from")!;
    expect(Date.parse(again) - Date.parse(first)).toBeGreaterThanOrEqual(
      10 * 60_000,
    );
  });

  // covers: AC-14, AC-17
  test("when the row behind the sheet leaves the list, the sheet closes and focus lands on the page's h1", async ({
    page,
    api,
  }) => {
    const approval = entry(2, {
      action: "approval.requested",
      mcp_tool: "delete_bucket",
    });
    // The first list, then the list a refetch reads without the first row.
    api.set(
      "GET /v1/agent_activity",
      { status: 200, body: listPage([entry(1), approval]) },
      { status: 200, body: listPage([approval]) },
    );
    await page.goto(activityPath());
    await hydrated(page);
    await page
      .getByRole("button", { name: "Details of bucket.created" })
      .click();
    await expect(
      page.getByRole("dialog", { name: "Agent activity" }),
    ).toBeVisible();

    // The window gains focus again, so the list is read again (TanStack's refetch on focus).
    await page.evaluate(() =>
      window.dispatchEvent(new Event("visibilitychange")),
    );

    await expect(page.getByRole("dialog")).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: "Details of bucket.created" }),
    ).toHaveCount(0);
    await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  });

  // covers: AC-12
  test("one filter change sends one request, never the old filters with a new anchor", async ({
    page,
    api,
  }) => {
    await page.goto(activityPath());
    await hydrated(page);
    await page.getByLabel("Way in", { exact: true }).click();
    await page.getByRole("option", { name: "Through MCP" }).click();
    await expect(page).toHaveURL(/[?&]via=mcp/);
    await expect.poll(() => api.sent("GET /v1/agent_activity").length).toBe(2);
    await page.waitForLoadState("networkidle");
    const sent = api
      .sent("GET /v1/agent_activity")
      .map((s) => new URLSearchParams(s.search).get("via"));
    expect(sent).toEqual([null, "mcp"]);
  });

  // covers: AC-16
  test("using every tab writes nothing to browser storage", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/agent_tokens", { status: 200, body: listPage([token]) });
    api.set("GET /v1/agent_activity", {
      status: 200,
      body: listPage([entry(1)]),
    });
    const storage = () =>
      page.evaluate(() => ({
        local: Object.keys(localStorage).sort(),
        session: Object.keys(sessionStorage).sort(),
      }));

    await page.goto(agentsPath);
    await hydrated(page);
    const before = await storage();
    await page.getByRole("button", { name: "Copy setup command" }).click();
    await expect(page.getByRole("status").getByText("Copied")).toBeVisible();

    await strip(page).getByRole("link", { name: "Activity" }).click();
    await page.getByLabel("Way in", { exact: true }).click();
    await page.getByRole("option", { name: "Through MCP" }).click();
    await page
      .getByRole("button", { name: "Details of bucket.created" })
      .click();
    await page.keyboard.press("Escape");

    await strip(page).getByRole("link", { name: "Setup" }).click();
    await page.getByRole("tab", { name: "Cursor" }).click();
    await strip(page).getByRole("link", { name: "Approvals" }).click();
    await expect(
      page.getByRole("heading", { name: "Pending approvals" }),
    ).toBeVisible();

    expect(await storage()).toEqual(before);
  });
});
