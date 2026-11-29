// Failure path of the token generator (spec 0004, AC-2, AC-14).
// Run: pnpm --filter @orvano/website test
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { describe, it } from "node:test";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const script = path.join(here, "tokens.mjs");
const run = (...args) =>
  spawnSync(process.execPath, [script, ...args], { encoding: "utf8" });

describe("tokens.mjs", () => {
  it("fails --check on a stale tokens.css and names the command to run", () => {
    const result = run(
      "--check",
      path.join(here, "fixtures", "stale-tokens", "tokens.css"),
    );
    assert.equal(result.status, 1);
    assert.match(
      result.stderr,
      /out of date.*pnpm --filter @orvano\/website tokens/,
    );
  });

  it("passes --check on a file it just wrote", async () => {
    const dir = await mkdtemp(path.join(tmpdir(), "orvano-tokens-"));
    try {
      const target = path.join(dir, "tokens.css");
      assert.equal(run(target).status, 0);
      const result = run("--check", target);
      assert.equal(result.status, 0, result.stderr);

      const css = await readFile(target, "utf8");
      assert.match(css, /:root \{\n {2}--bg: #F7F8FA;/);
      assert.match(css, /:root\[data-theme="dark"\] \{\n {2}--bg: #0E1116;/);
      // data-theme is always on <html> (dark in the built HTML), so no media query block.
      assert.doesNotMatch(css, /prefers-color-scheme/);
      assert.match(css, /--text-mono: 13px;/);
    } finally {
      await rm(dir, { recursive: true, force: true });
    }
  });

  it("the committed tokens.css matches tokens.json", () => {
    const result = run("--check");
    assert.equal(result.status, 0, result.stderr);
  });
});
