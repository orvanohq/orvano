import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";

import { Report, StepFailure } from "../src/report.ts";

function report(dir: string): Report {
  return new Report(
    {
      version: "0.3.0-gate.local",
      url: "http://localhost",
      mode: "local",
      startedAt: "2026-12-09T00:00:00.000Z",
      node: "26.0.0",
      platform: "darwin arm64",
      digests: "",
      sdk: "packed",
      cli: "--cli x",
      flutter: "stamped",
      commit: "abc",
    },
    dir,
  );
}

test("registered secrets and every Orvano token shape are redacted from what the report writes", async () => {
  const dir = mkdtempSync(join(tmpdir(), "gate-report-"));
  try {
    const r = report(dir);
    r.secret("hunter2-is-a-password");
    r.secret("short");
    await r.step("one", "Step one", (note) => {
      note(
        "password hunter2-is-a-password and token ora_abcdefghijklmnopqrstuvwx",
      );
      note("cookie __Host-orvano_session=abc.def; Path=/");
      note("the word short stays");
      return Promise.resolve();
    });
    await assert.rejects(
      r.step("two", "Step two", () => {
        throw new StepFailure(
          "orl_0123456789abcdefghijkl leaked hunter2-is-a-password",
        );
      }),
      StepFailure,
    );
    r.skip([["three", "Step three"]]);
    r.write("extra ork_0123456789abcdefghijkl");
    const md = readFileSync(join(dir, "report.md"), "utf8");
    const json = readFileSync(join(dir, "report.json"), "utf8");
    for (const text of [md, json]) {
      assert.doesNotMatch(text, /hunter2-is-a-password/);
      assert.doesNotMatch(text, /ora_abcdef|orl_0123|ork_0123/);
      assert.doesNotMatch(text, /session=abc/);
      assert.match(text, /short stays/);
    }
    assert.equal(r.passed, false);
    assert.deepEqual(
      r.steps.map((s) => s.status),
      ["passed", "failed", "skipped"],
    );
    assert.match(md, /\*\*Result\*\*: failed/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test("a long failure is clipped to 4,000 characters", async () => {
  const dir = mkdtempSync(join(tmpdir(), "gate-report-"));
  try {
    const r = report(dir);
    await assert.rejects(
      r.step("big", "Big", () => {
        throw new StepFailure("x".repeat(10_000));
      }),
    );
    assert.ok((r.steps[0]?.failure?.length ?? 0) < 4_100);
    assert.match(r.steps[0]?.failure ?? "", /6000 more characters/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
