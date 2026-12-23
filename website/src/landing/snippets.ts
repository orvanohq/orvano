/**
 * The commands the landing page shows, read from the docs pages that own them (spec 0100). When a docs page or a
 * heading moves, the build fails here: change the row, never paste the command.
 */
import { docsFence, type FencePick } from "./docsFence";

const sources = import.meta.glob<string>(
  "/src/content/docs/docs/start/*.{md,mdx}",
  { query: "?raw", import: "default", eager: true },
);

function read(pick: FencePick): string {
  const text = [".mdx", ".md"]
    .map((ending) => sources[`/src/content/docs/${pick.page}${ending}`])
    .find((source) => source !== undefined);
  if (text === undefined) {
    throw new Error(
      `Landing page snippet: no docs page ${pick.page}. Update src/landing/snippets.ts.`,
    );
  }
  return docsFence(text, pick);
}

const oauthPage = "docs/start/mcp-oauth";

export const installCommand = read({
  page: "docs/start/install",
  heading: null,
  lang: "bash",
  startsWith: "curl -fsSL https://get.orvano.dev",
});

export interface EditorSetup {
  /** The editor, spelled as its heading on the docs page. */
  editor: string;
  /** Where the block goes: a file, or the terminal. */
  target: string;
  code: string;
  /** What to do next, word for word as the docs page says it (tests/landing.spec.ts compares them). */
  next: string;
}

export const editorSetups: EditorSetup[] = [
  {
    editor: "Claude Code",
    target: "Terminal",
    code: read({
      page: oauthPage,
      heading: "Claude Code",
      lang: "bash",
      startsWith: "claude mcp add",
    }),
    next: "Then run /mcp in Claude Code and pick orvano to sign in.",
  },
  {
    editor: "Cursor",
    target: ".cursor/mcp.json",
    code: read({
      page: oauthPage,
      heading: "Cursor",
      lang: "json",
      startsWith: "{",
    }),
    next: "Cursor shows that the server needs a sign in; choose it to open your browser.",
  },
  {
    editor: "VS Code",
    target: ".vscode/mcp.json",
    code: read({
      page: oauthPage,
      heading: "VS Code",
      lang: "json",
      startsWith: "{",
    }),
    next: "VS Code asks you to sign in when it first starts the server.",
  },
];
