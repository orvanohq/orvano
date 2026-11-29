// Failure paths of the raw colour guard (spec 0004, AC-2, AC-14).
// Run: pnpm --filter @orvano/website test
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import path from "node:path";
import { describe, it } from "node:test";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));

const check = (name) =>
  spawnSync(
    process.execPath,
    [path.join(here, "check-colours.mjs"), path.join(here, "fixtures", name)],
    { encoding: "utf8" },
  );

describe("check-colours.mjs", () => {
  it("passes a clean folder: tokens, color-mix of tokens, prose #123, and the exempt tokens.css", () => {
    const result = check("clean");
    assert.equal(result.status, 0, result.stderr);
  });

  for (const [name, where, message] of [
    ["hex-colour", "site.css:2", "hex colour: #2f5bff"],
    [
      "colour-function",
      "Box.astro:5",
      "colour function with a literal: rgb(0 0 0 / 50%)",
    ],
    [
      "markdown-style",
      "page.mdx:3",
      "colour function with a literal: hsl(220 90% 50%)",
    ],
  ]) {
    it(`fails ${name}, naming the file and line`, () => {
      const result = check(name);
      assert.equal(result.status, 1);
      assert.ok(result.stderr.includes(`${where} ${message}`), result.stderr);
    });
  }
});
