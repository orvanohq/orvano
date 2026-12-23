import assert from "node:assert/strict";
import { test } from "node:test";
import { docsFence } from "../src/landing/docsFence.ts";

// Spec 0100, AC-6: the landing page's commands come out of the docs pages, or the build stops.
const page = `---
title: A page
description: "# not a heading"
---

Intro text.

\`\`\`bash
# a comment, not a heading
curl one | sh
\`\`\`

\`\`\`bash
curl two
\`\`\`

## Setup

### Claude Code

Words first.

\`\`\`json
{ "a": 1 }
\`\`\`

\`\`\`bash
claude mcp add \\
  --flag
\`\`\`

### Cursor

No block here.

### Twice

### Twice

\`\`\`bash
x
\`\`\`
`;

const pick = (over) => ({
  page: "docs/start/a",
  heading: null,
  lang: "bash",
  startsWith: "",
  ...over,
});

test("takes the first block of the intro, comments and all", () => {
  assert.equal(
    docsFence(page, pick({ startsWith: "# a comment" })),
    "# a comment, not a heading\ncurl one | sh",
  );
});

test("takes the first block of the language under the heading", () => {
  assert.equal(
    docsFence(page, pick({ heading: "Claude Code", startsWith: "claude" })),
    "claude mcp add \\\n  --flag",
  );
});

test("reads a page with Windows line ends the same way", () => {
  assert.equal(
    docsFence(
      page.replaceAll("\n", "\r\n"),
      pick({ heading: "Claude Code", lang: "json" }),
    ),
    '{ "a": 1 }',
  );
});

test("a block nested in a longer fence is not a block of the page", () => {
  const nested = "````md\n```bash\ninner\n```\n````\n\n```bash\nouter\n```\n";
  assert.equal(docsFence(nested, pick({})), "outer");
});

for (const [name, over, message] of [
  [
    "a missing heading",
    { heading: "Windsurf" },
    /"Windsurf" on docs\/start\/a: the page has no such heading/,
  ],
  [
    "a repeated heading",
    { heading: "Twice" },
    /"Twice" on docs\/start\/a: the page has this heading more than once/,
  ],
  [
    "a heading with no block",
    { heading: "Cursor" },
    /"Cursor" on docs\/start\/a: no bash code block stands there/,
  ],
  [
    "a parent heading, whose text ends at the next heading",
    { heading: "Setup" },
    /no bash code block stands there/,
  ],
  [
    "a block that starts another way",
    { startsWith: "wget" },
    /the intro of docs\/start\/a: the bash block starts with .* not "wget"/,
  ],
]) {
  test(`throws on ${name}`, () => {
    assert.throws(() => docsFence(page, pick(over)), message);
  });
}
