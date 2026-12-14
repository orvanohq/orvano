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
  /** Sign in with the browser (OAuth), or `null` for an editor the docs give no remote setup for. */
  remote: Snippet | null;
  /** `orvano mcp` over stdio. */
  local: Snippet;
};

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
  },
  {
    id: "cursor",
    name: "Cursor",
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
  },
  {
    id: "vs-code",
    name: "VS Code",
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
  },
  {
    id: "windsurf",
    name: "Windsurf",
    remote: null,
    local: {
      file: "~/.codeium/windsurf/mcp_config.json",
      label: "Windsurf configuration",
      intro: "Add the server to ~/.codeium/windsurf/mcp_config.json.",
      text: () => stdioServers("mcpServers"),
    },
  },
  {
    id: "codex",
    name: "Codex",
    remote: null,
    local: {
      file: "~/.codex/config.toml",
      label: "Codex configuration",
      intro: "Add the server to ~/.codex/config.toml.",
      text: () => `[mcp_servers.orvano]
command = "orvano"
args = ["mcp"]`,
    },
  },
  {
    id: "claude-desktop",
    name: "Claude Desktop",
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
  },
];

/** The Connect your AI card's command with browser sign in (spec 0080, AC-11): Claude Code's remote command. */
export const remoteCommand = (values: SnippetValues) =>
  editors[0]!.remote!.text(values);

/** The card's command without browser sign in: Claude Code's local command. */
export const localCommand = (values: SnippetValues) =>
  editors[0]!.local.text(values);
