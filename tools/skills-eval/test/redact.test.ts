import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import { Redactor, credentialPatternsRedact } from "../src/redact.ts";

interface Case {
  readonly input: string;
  readonly expected: string;
}

const casesFile = new URL(
  "../../fixtures/redaction/cases.json",
  import.meta.url,
);
const cases = (JSON.parse(readFileSync(casesFile, "utf8")) as { cases: Case[] })
  .cases;

test("the port answers every shared CredentialPatterns case like the C# rules", () => {
  assert.ok(cases.length >= 15);
  for (const c of cases) {
    assert.equal(credentialPatternsRedact(c.input), c.expected, c.input);
  }
});

test("a registered value is blanked before the patterns, wherever it appears", () => {
  const r = new Redactor();
  r.register("plain-looking-value-123");
  assert.equal(
    r.redact("echo plain-looking-value-123 | cat"),
    "echo [redacted] | cat",
  );
});

test("short values are not registered, so words survive", () => {
  const r = new Redactor();
  r.register("abc");
  r.register("");
  r.register(undefined);
  assert.deepEqual(r.values(), []);
  assert.equal(r.redact("abc def"), "abc def");
});

test("the model key and GitHub tokens are blanked without being registered", () => {
  const r = new Redactor();
  const out = r.redact(
    `ANTHROPIC=sk-ant-api03-${"x".repeat(40)} gh=ghp_${"a".repeat(36)} pat=github_pat_${"b".repeat(40)} ghs_${"c".repeat(36)}`,
  );
  assert.doesNotMatch(out, /sk-ant-api03-x/);
  assert.doesNotMatch(out, /ghp_a/);
  assert.doesNotMatch(out, /github_pat_b/);
  assert.doesNotMatch(out, /ghs_c/);
});

test("longer registered values win over a shorter one they contain", () => {
  const r = new Redactor();
  r.register("secret-short");
  r.register("secret-short-and-longer");
  assert.equal(r.redact("x secret-short-and-longer y"), "x [redacted] y");
  assert.deepEqual(r.values(), ["secret-short-and-longer", "secret-short"]);
});

test("a long run of name characters is redacted in linear time", () => {
  const started = performance.now();
  credentialPatternsRedact("a-".repeat(32 * 1024) + "token=made-up");
  assert.ok(performance.now() - started < 2000);
});
