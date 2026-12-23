import assert from "node:assert/strict";
import {
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync,
  existsSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";

import { runOkWhenListed } from "../src/exec.ts";
import {
  copyFlutterApp,
  lockedVersion,
  rewritePubspec,
} from "../src/flutter.ts";
import { flutterSource } from "../src/options.ts";
import { Report, StepFailure, StepLeftOut } from "../src/report.ts";
import { repoRoot } from "../src/run.ts";

const pubspec = readFileSync(
  join(repoRoot, "tools/alpha-gate/flutter/pubspec.yaml"),
  "utf8",
);

test("the Flutter app asks for exactly the released version, or for the two stamped folders", () => {
  const released = rewritePubspec(
    pubspec,
    flutterSource(undefined, "0.3.0-beta.1"),
  );
  assert.match(released, /^ {2}orvano_flutter: 0\.3\.0-beta\.1$/m);
  assert.doesNotMatch(released, /dependency_overrides|any #/);

  const stamped = rewritePubspec(
    pubspec,
    flutterSource("/tmp/stamp/dart", "0.3.0-gate.local"),
  );
  assert.match(
    stamped,
    /orvano_flutter:\n {4}path: "\/tmp\/stamp\/dart\/orvano_flutter"/,
  );
  assert.match(
    stamped,
    /dependency_overrides:\n {2}orvano:\n {4}path: "\/tmp\/stamp\/dart\/orvano"\n/,
  );
  assert.throws(
    () => rewritePubspec("name: x\n", flutterSource(undefined, "0.3.0")),
    StepFailure,
  );
});

test("the app is copied with its test, and the lock file's version is read", () => {
  const dir = mkdtempSync(join(tmpdir(), "gate-flutter-"));
  try {
    copyFlutterApp(repoRoot, dir, flutterSource(undefined, "0.3.0"));
    assert.ok(existsSync(join(dir, "test/gate_test.dart")));
    assert.ok(existsSync(join(dir, "lib")));
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
  const lock =
    'packages:\n  orvano:\n    dependency: transitive\n    version: "0.3.0"\n  orvano_flutter:\n    dependency: "direct main"\n    version: "0.3.0-beta.1"\n';
  assert.equal(lockedVersion(lock, "orvano_flutter"), "0.3.0-beta.1");
  assert.equal(lockedVersion(lock, "orvano"), "0.3.0");
  assert.equal(lockedVersion(lock, "missing"), undefined);
});

test("a step left out does not stop the run or fail the report; a step that never ran does", async () => {
  const facts = {
    version: "0.3.0",
    url: "http://localhost",
    mode: "local",
    startedAt: "",
    node: "",
    platform: "",
    digests: "",
    sdk: "",
    cli: "",
    flutter: "",
    commit: "",
  } as const;
  const report = new Report(facts, tmpdir());
  await report.step("flutter", "Flutter", () =>
    Promise.reject(new StepLeftOut("no flutter here")),
  );
  assert.equal(report.steps[0]?.status, "skipped");
  assert.deepEqual(report.steps[0].notes, ["Skipped: no flutter here"]);
  assert.equal(report.passed, true);
  report.skip([["app", "App"]]);
  assert.equal(report.passed, false);
});

test("an install is tried again only while the registry does not list the version", async () => {
  const dir = mkdtempSync(join(tmpdir(), "gate-registry-"));
  const count = join(dir, "count");
  // Refuses twice the way npm and pub do, then installs; or fails at once for another reason.
  const script = join(dir, "install.cjs");
  writeFileSync(
    script,
    `const fs = require("node:fs");
const [, , file, message] = process.argv;
const n = (fs.existsSync(file) ? Number(fs.readFileSync(file, "utf8")) : 0) + 1;
fs.writeFileSync(file, String(n));
if (n < 3) { console.error(message); process.exit(1); }
`,
  );
  try {
    for (const message of [
      "npm error code ETARGET",
      "Because app depends on orvano_flutter 0.3.0 which doesn't match any versions, version solving failed.",
    ]) {
      rmSync(count, { force: true });
      await runOkWhenListed(
        process.execPath,
        [script, count, message],
        {},
        5_000,
        10,
      );
      assert.equal(readFileSync(count, "utf8"), "3");
    }
    rmSync(count, { force: true });
    await assert.rejects(
      runOkWhenListed(
        process.execPath,
        [script, count, "disk full"],
        {},
        5_000,
        10,
      ),
      /disk full/,
    );
    assert.equal(readFileSync(count, "utf8"), "1");
    rmSync(count, { force: true });
    await assert.rejects(
      runOkWhenListed(process.execPath, [script, count, "ETARGET"], {}, 0, 10),
      /ETARGET/,
    );
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
