"use strict";

// The launcher end to end (spec 0077, AC-1, AC-2): a copy of the package in a temporary node_modules, with a shell
// script standing in for the native binary. Unix only (the stand in is a shell script); the release workflow runs
// the real binary through the launcher on Windows too. Run: node --test cli/npm/test/

const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { spawn } = require("node:child_process");
const { PLATFORMS } = require("../lib/platform.js");

const root = path.resolve(__dirname, "..");
const key = `${process.platform}-${process.arch}`;
const entry = PLATFORMS[key];
const musl = process.platform === "linux" && !process.report.getReport().header.glibcVersionRuntime;
const made = [];
test.after(() => {
  for (const dir of made) fs.rmSync(dir, { recursive: true, force: true });
});
const skip = process.platform === "win32" || !entry || musl ? "needs a supported Unix platform" : false;
// A launcher that dies early leaves the stand in holding the pipes: fail in time instead of hanging the run.
const options = { skip, timeout: 20_000 };

const STAND_IN = `#!/bin/sh
case "$1" in
  args) shift; for a in "$@"; do printf '[%s]\\n' "$a"; done ;;
  stdin) cat ;;
  exit) exit "$2" ;;
  signal) kill -"$2" $$; sleep 5 ;;
  wait)
    trap 'echo got-int' INT
    trap 'echo got-term; exit 42' TERM
    echo ready
    while :; do sleep 0.05; done ;;
esac
`;

/** Makes node_modules/@orvano/cli (a copy of cli/npm) and, unless told not to, the platform package. */
function install({ platformPackage = true, binary = true, mode = 0o755 } = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "orvano-launcher-"));
  made.push(dir);
  const cli = path.join(dir, "node_modules", "@orvano", "cli");
  fs.mkdirSync(cli, { recursive: true });
  for (const part of ["bin", "lib", "package.json"]) {
    fs.cpSync(path.join(root, part), path.join(cli, part), { recursive: true });
  }
  if (platformPackage) {
    const pkg = path.join(dir, "node_modules", ...entry.pkg.split("/"));
    fs.mkdirSync(path.join(pkg, "bin"), { recursive: true });
    fs.writeFileSync(path.join(pkg, "package.json"), JSON.stringify({ name: entry.pkg, version: "0.0.0" }));
    if (binary) {
      const file = path.join(pkg, "bin", entry.exe);
      fs.writeFileSync(file, STAND_IN);
      fs.chmodSync(file, mode);
    }
  }
  return { dir, launcher: path.join(cli, "bin", "orvano.js") };
}

function run(launcher, args, { input, onStdout } = {}) {
  return new Promise((resolve) => {
    const child = spawn(process.execPath, [launcher, ...args], { stdio: ["pipe", "pipe", "pipe"] });
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (chunk) => {
      stdout += chunk;
      if (onStdout) onStdout(stdout, child);
    });
    child.stderr.on("data", (chunk) => (stderr += chunk));
    child.on("close", (code, signal) => resolve({ code, signal, stdout, stderr }));
    child.stdin.end(input ?? "");
  });
}

test("passes the arguments unchanged", options, async () => {
  const { launcher } = install();
  const result = await run(launcher, ["args", "--json", "a b", "", "$HOME", "ü"]);
  assert.equal(result.stdout, "[--json]\n[a b]\n[]\n[$HOME]\n[ü]\n");
  assert.equal(result.code, 0);
  assert.equal(result.stderr, "");
});

test("hands stdin to the binary", options, async () => {
  const { launcher } = install();
  const result = await run(launcher, ["stdin"], { input: '{"jsonrpc":"2.0"}\n' });
  assert.equal(result.stdout, '{"jsonrpc":"2.0"}\n');
  assert.equal(result.code, 0);
});

test("exits with the binary's exit code", options, async () => {
  const { launcher } = install();
  for (const code of [0, 1, 3, 10, 130]) {
    const result = await run(launcher, ["exit", String(code)]);
    assert.equal(result.code, code);
  }
});

test("ends by the signal that ended the binary", options, async () => {
  const { launcher } = install();
  const result = await run(launcher, ["signal", "TERM"]);
  assert.equal(result.signal, "SIGTERM");
  assert.equal(result.code, null);
});

test("passes SIGTERM on, but not a SIGINT sent to the launcher alone", options, async () => {
  const { launcher } = install();
  let sent = false;
  const result = await run(launcher, ["wait"], {
    onStdout: (stdout, child) => {
      if (!sent && stdout.includes("ready")) {
        sent = true;
        child.kill("SIGINT");
        setTimeout(() => child.kill("SIGTERM"), 300);
      }
    },
  });
  assert.equal(result.stdout, "ready\ngot-term\n");
  assert.equal(result.code, 42);
});

test("puts back a dropped executable bit", options, async () => {
  const { launcher } = install({ mode: 0o644 });
  const result = await run(launcher, ["exit", "7"]);
  assert.equal(result.code, 7);
});

test("a missing platform package is one line on stderr and exit 1", options, async () => {
  const { launcher } = install({ platformPackage: false });
  const result = await run(launcher, ["--version"]);
  assert.equal(result.code, 1);
  assert.equal(result.stdout, "");
  assert.equal(
    result.stderr,
    `orvano: the package ${entry.pkg} is not installed. It is an optional dependency of @orvano/cli: ` +
      "install @orvano/cli again with optional dependencies (without --omit=optional or --no-optional).\n",
  );
});

test("a binary that cannot start names its path", options, async () => {
  const { dir, launcher } = install({ binary: false });
  const result = await run(launcher, ["--version"]);
  assert.equal(result.code, 1);
  assert.equal(result.stdout, "");
  const binary = path.join(fs.realpathSync(dir), "node_modules", ...entry.pkg.split("/"), "bin", entry.exe);
  assert.match(result.stderr, /^orvano: could not start .+: .*ENOENT.*\n$/);
  assert.ok(result.stderr.includes(path.basename(binary)), result.stderr);
  assert.equal(result.stderr.split("\n").length, 2);
});

test("a file that is no binary gives the system's answer, never a stack trace", options, async () => {
  const { dir, launcher } = install({ binary: false });
  const file = path.join(dir, "node_modules", ...entry.pkg.split("/"), "bin", entry.exe);
  fs.writeFileSync(file, Buffer.from([0, 1, 2, 3]));
  fs.chmodSync(file, 0o755);
  const result = await run(launcher, ["--version"]);
  assert.equal(result.stdout, "");
  assert.doesNotMatch(result.stderr, /node:internal|^\s+at /m);
  if (process.platform === "darwin") {
    // macOS refuses the exec, and Node throws ENOEXEC: the launcher's one line.
    assert.equal(result.code, 1);
    assert.match(result.stderr, /^orvano: could not start .+: .*ENOEXEC.*\n$/);
    assert.equal(result.stderr.split("\n").length, 2);
  } else {
    // glibc's execvp runs a file with no known format through /bin/sh, which fails it with 126 or 127; the launcher
    // passes that exit code through like any other.
    assert.ok([126, 127].includes(result.code), `exit ${result.code}: ${result.stderr}`);
  }
});

test("the package carries no install script and no dependency", () => {
  const manifest = JSON.parse(fs.readFileSync(path.join(root, "package.json"), "utf8"));
  assert.equal(manifest.name, "@orvano/cli");
  assert.equal(manifest.version, "0.0.0");
  assert.equal(manifest.private, true);
  assert.deepEqual(manifest.bin, { orvano: "bin/orvano.js" });
  assert.equal(manifest.scripts, undefined);
  assert.equal(manifest.dependencies, undefined);
  assert.equal(manifest.optionalDependencies, undefined);
  assert.deepEqual(manifest.files, ["bin", "lib", "README.md", "LICENSE"]);
  assert.equal(manifest.license, "MIT");
  assert.ok(fs.statSync(path.join(root, "bin", "orvano.js")).mode & 0o100, "bin/orvano.js is executable in git");
});
