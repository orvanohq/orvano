// Failure paths of the sample rules and the sample compile (spec 0004, AC-8, AC-10, AC-14).
// Run: pnpm --filter @orvano/website test
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createRequire } from "node:module";
import path from "node:path";
import { describe, it } from "node:test";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const fixture = (name) => path.join(here, "fixtures", name);

const check = (name) =>
  spawnSync(
    process.execPath,
    [path.join(here, "check-samples.mjs"), fixture(name)],
    {
      encoding: "utf8",
    },
  );

describe("check-samples.mjs", () => {
  it("passes a clean folder, whose generated types files no page shows (spec 0036)", () => {
    const result = check("clean");
    assert.equal(result.status, 0, result.stderr);
  });

  for (const [name, file, line, message] of [
    ["ts-fence", "page.md", 3, 'language "ts" is not on the inline list'],
    ["no-language", "page.md", 3, "code block has no language"],
    ["direct-code", "page.mdx", 3, "uses <Code> directly"],
    [
      "missing-sample",
      "page.mdx",
      3,
      "points at a file that is not in website/samples/",
    ],
    ["expression-sample", "page.mdx", 3, "as a plain string"],
    ["unshown-sample", "orphan.ts", 1, "is shown by no page"],
    [
      "skill-missing-sample",
      "SKILL.md",
      5,
      'sample marker "typescript/gone.ts" points at a file that is not in website/samples/',
    ],
  ]) {
    it(`fails ${name}, naming the file and line`, () => {
      const result = check(name);
      assert.equal(result.status, 1);
      assert.match(result.stderr, new RegExp(`${name}/.*${file}:${line} `));
      assert.ok(result.stderr.includes(message), result.stderr);
    });
  }

  it("counts a sample a skill's marker shows as shown (spec 0078, AC-7)", () => {
    const result = check("skill-sample");
    assert.equal(result.status, 0, result.stderr);
  });

  it("hints to move program code to samples/", () => {
    assert.match(check("ts-fence").stderr, /website\/samples\/<language>\//);
  });

  // Spec 0085, AC-10, AC-11 and AC-13: inline json and yaml parse, and /v1 requests name real operations.
  it("passes inline blocks that parse and requests the contract knows", () => {
    // Multi document yaml, a query string, HTTP/1.1, a templated segment, a `…` segment, paths outside /v1/,
    // a fence indented inside a list item and a jsonc block (never parsed).
    const result = check("inline-good");
    assert.equal(result.status, 0, result.stderr);
  });

  for (const [line, message] of [
    [3, "json block does not parse: "],
    [7, "yaml block does not parse: "],
    [
      12,
      'request "PUT /v1/projects" matches no operation in contract/openapi.json',
    ],
    [
      13,
      'request "GET /v1/nope" matches no operation in contract/openapi.json',
    ],
    [
      14,
      'request "GET /v1/db/tables/posts/extra" matches no operation in contract/openapi.json',
    ],
  ]) {
    it(`fails inline-bad at line ${line}: ${message.split(" ")[0]}`, () => {
      const result = check("inline-bad");
      assert.equal(result.status, 1);
      assert.ok(
        result.stderr.includes(
          `inline-bad/src/content/docs/page.md:${line} ${message}`,
        ),
        result.stderr,
      );
    });
  }
});

describe("samples:check (tsc)", () => {
  const tsc = createRequire(import.meta.url).resolve("typescript/bin/tsc");
  const compile = (project) =>
    spawnSync(process.execPath, [tsc, "--noEmit", "-p", project], {
      encoding: "utf8",
    });

  it("compiles a clean sample", () => {
    const result = compile(fixture("clean/samples/typescript"));
    assert.equal(result.status, 0, result.stdout);
  });

  it("exits non zero on a type error", () => {
    const result = compile(fixture("type-error"));
    assert.notEqual(result.status, 0);
    assert.match(result.stdout, /broken\.ts.*TS2322/);
  });
});
