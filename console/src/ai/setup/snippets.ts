/**
 * Every editor's setup text the console shows (spec 0080, AC-11, AC-15), in one place. Each text is the docs' own text
 * for that editor, word for word, with the example address and project replaced: `/docs/start/mcp-oauth/` for the
 * remote blocks and `/docs/start/local-mcp/` for the local ones. A Playwright test puts the examples back and finds
 * every text in those two pages, so the console and the docs cannot drift apart.
 */

/** What a snippet is filled with: `mcp_setup.get` and the project in use. */
export type SnippetValues = {
  /** The MCP endpoint, `mcp_setup.url`. */
  url: string;
  /** The instance's origin, `mcp_setup.server_url`. */
  serverUrl: string;
  /** The project's `prj_` ID. */
  project: string;
};

/** The values the docs pages use, so the drift test can rebuild their text. */
export const docsExample: SnippetValues = {
  url: "https://orvano.example.com/mcp",
  serverUrl: "https://orvano.example.com",
  project: "prj_01jf0000000000000000000000",
};

/** One block: a command to run or a file's text. */
export type Snippet = {
  /** The file the text goes in, or `null` for a command run in a terminal. */
  file: string | null;
  /** The code block's accessible name. */
  label: string;
  /** What to do with it, one sentence. */
  intro: string;
  text: (values: SnippetValues) => string;
};

/** One editor's tab on the Setup page. */
export type Editor = {
  id: string;
  name: string;
  /**
   * `orvano init --agent` for this editor (spec 0079): its `--editor` value and the settings file it writes, or `null`
   * for an editor whose settings are user wide, which `init` never touches.
   */
  init: { flag: string; file: string } | null;
  /** Sign in with the browser (OAuth), or `null` for an editor the docs give no remote setup for. */
  remote: Snippet | null;
  /** `orvano mcp` over stdio. */
  local: Snippet;
  /**
   * How an editor `init` does not set up gets the skills (spec 0078): `orvano skills install` for one that reads a
   * skills folder, or `null` with `skillsNote` for one that reads them only over MCP. `null` for an `init` editor.
   */
  skills: Snippet | null;
  /** One sentence for an editor that installs no skills, or `null`. */
  skillsNote: string | null;
};

/**
 * `orvano init --agent` for this server and project (spec 0080, follow up; spec 0079): links the folder, writes the MCP
 * settings for the editors it finds (or the one `editor` names) and installs the skills. `--url` and `--project` pick
 * this server and this project, so it needs no prompt and never links the folder to another one.
 */
export const initCommand = (
  { serverUrl, project }: SnippetValues,
  editor?: string,
) =>
  `orvano init --agent${editor ? ` --editor ${editor}` : ""} --url ${serverUrl} --project ${project}`;

const stdioServers = (key: string, extra = "") => `{
  "${key}": {
    "orvano": {${extra}
      "command": "orvano",
      "args": ["mcp"]
    }
  }
}`;

export const editors: readonly Editor[] = [
  {
    id: "claude-code",
    name: "Claude Code",
    init: { flag: "claude", file: ".mcp.json" },
    remote: {
      file: null,
      label: "Claude Code sign in command",
      intro:
        "Run this, then run /mcp in Claude Code and pick orvano to sign in.",
      text: ({ url }) => `claude mcp add --transport http orvano ${url}`,
    },
    local: {
      file: null,
      label: "Claude Code local command",
      intro: "Run this in your project folder.",
      text: () => "claude mcp add orvano -- orvano mcp",
    },
    skills: null,
    skillsNote: null,
  },
  {
    id: "cursor",
    name: "Cursor",
    init: { flag: "cursor", file: ".cursor/mcp.json" },
    remote: {
      file: ".cursor/mcp.json",
      label: "Cursor sign in configuration",
      intro:
        "Add the server to .cursor/mcp.json. Cursor shows that the server needs a sign in; choose it to open your browser.",
      text: ({ url }) => `{
  "mcpServers": {
    "orvano": {
      "url": "${url}"
    }
  }
}`,
    },
    local: {
      file: ".cursor/mcp.json",
      label: "Cursor configuration",
      intro: "Add the server to .cursor/mcp.json in your project.",
      text: () => stdioServers("mcpServers"),
    },
    skills: null,
    skillsNote: null,
  },
  {
    id: "vs-code",
    name: "VS Code",
    init: { flag: "copilot", file: ".vscode/mcp.json" },
    remote: {
      file: ".vscode/mcp.json",
      label: "VS Code sign in configuration",
      intro:
        "Add the server to .vscode/mcp.json. VS Code asks you to sign in when it first starts the server.",
      text: ({ url }) => `{
  "servers": {
    "orvano": {
      "type": "http",
      "url": "${url}"
    }
  }
}`,
    },
    local: {
      file: ".vscode/mcp.json",
      label: "VS Code configuration",
      intro: "Add the server to .vscode/mcp.json in your project.",
      text: () => stdioServers("servers", `\n      "type": "stdio",`),
    },
    skills: null,
    skillsNote: null,
  },
  {
    id: "windsurf",
    name: "Windsurf",
    init: null,
    remote: null,
    local: {
      file: "~/.codeium/windsurf/mcp_config.json",
      label: "Windsurf configuration",
      intro: "Add the server to ~/.codeium/windsurf/mcp_config.json.",
      text: () => stdioServers("mcpServers"),
    },
    skills: {
      file: null,
      label: "Windsurf skills command",
      intro:
        "Run this in your project folder to add the Orvano skills to .windsurf/skills/.",
      text: () => "orvano skills install --agent windsurf",
    },
    skillsNote: null,
  },
  {
    id: "codex",
    name: "Codex",
    init: { flag: "codex", file: ".codex/config.toml" },
    remote: null,
    local: {
      file: "~/.codex/config.toml",
      label: "Codex configuration",
      intro: "Add the server to ~/.codex/config.toml.",
      text: () => `[mcp_servers.orvano]
command = "orvano"
args = ["mcp"]`,
    },
    skills: null,
    skillsNote: null,
  },
  {
    id: "claude-desktop",
    name: "Claude Desktop",
    init: null,
    remote: null,
    local: {
      file: "claude_desktop_config.json",
      label: "Claude Desktop configuration",
      intro:
        "Claude Desktop does not start servers in your project folder, so this names the server and the project. Open Settings, then Developer, then Edit Config, and add:",
      text: ({ serverUrl, project }) => `{
  "mcpServers": {
    "orvano": {
      "command": "orvano",
      "args": [
        "mcp",
        "--url",
        "${serverUrl}",
        "--project",
        "${project}"
      ]
    }
  }
}`,
    },
    skills: null,
    skillsNote:
      "Claude Desktop reads the Orvano skills through the MCP server's get_skill tool, so there is nothing to install.",
  },
];

/** The Connect your AI card's command with browser sign in (spec 0080, AC-11): Claude Code's remote command. */
export const remoteCommand = (values: SnippetValues) =>
  editors[0]!.remote!.text(values);

/** The card's command without browser sign in: Claude Code's local command. */
export const localCommand = (values: SnippetValues) =>
  editors[0]!.local.text(values);
