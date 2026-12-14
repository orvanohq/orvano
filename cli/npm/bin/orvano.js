#!/usr/bin/env node
"use strict";

// The npm launcher of the orvano CLI (spec 0077). It finds the native binary in the optional platform package
// npm installed for this machine, runs it with the same arguments and terminal, and ends the way the binary ended.
// It needs no install script and downloads nothing.

const { spawn } = require("node:child_process");
const fs = require("node:fs");
const os = require("node:os");
const { currentBinary } = require("../lib/platform.js");

function fail(message) {
  process.stderr.write(`orvano: ${message}\n`);
  process.exit(1);
}

let binary;
try {
  binary = currentBinary();
} catch (error) {
  fail(error.message);
}

// A package manager that drops the executable bit (some unpack tarballs with 0644) would stop the binary from
// starting; put it back when we can.
if (process.platform !== "win32") {
  try {
    fs.accessSync(binary, fs.constants.X_OK);
  } catch {
    try {
      fs.chmodSync(binary, 0o755);
    } catch {
      // The spawn below reports the real error.
    }
  }
}

// The terminal sends Ctrl+C (SIGINT, or SIGBREAK on Windows) to the whole process group, so the binary already has
// it: keep the launcher alive until the binary ends instead of sending it twice. A SIGTERM or SIGHUP sent to the
// launcher alone is passed on. The handlers go in before the spawn: the binary can be running (and the terminal
// sending Ctrl+C to both) before spawn returns.
let child;
const ignored = ["SIGINT", "SIGQUIT", "SIGBREAK"];
const forwarded = ["SIGTERM", "SIGHUP"];
const handlers = new Map();
for (const signal of [...ignored, ...forwarded]) {
  const handler = forwarded.includes(signal)
    ? () => {
        if (!child) process.exit(128 + os.constants.signals[signal]);
        if (child.exitCode === null && child.signalCode === null) child.kill(signal);
      }
    : () => {};
  try {
    process.on(signal, handler);
    handlers.set(signal, handler);
  } catch {
    // This platform has no such signal.
  }
}

// Node reports ENOENT and EACCES as an "error" event but may throw others here (ENOEXEC on macOS for a file that is
// no binary; glibc instead hands such a file to /bin/sh, whose exit code passes through like any other).
try {
  child = spawn(binary, process.argv.slice(2), { stdio: "inherit" });
} catch (error) {
  fail(`could not start ${binary}: ${error.message}`);
}

child.on("error", (error) => fail(`could not start ${binary}: ${error.message}`));

child.on("exit", (code, signal) => {
  if (signal) {
    // End by the same signal, so a shell sees what the binary saw. If it does not end us (an ignored signal, or
    // Windows), exit with the shell convention 128 + n.
    const number = os.constants.signals[signal];
    process.exitCode = number ? 128 + number : 1;
    for (const [name, handler] of handlers) process.removeListener(name, handler);
    try {
      process.kill(process.pid, signal);
    } catch {
      // Fall through to the exit code.
    }
    setImmediate(() => process.exit());
    return;
  }
  process.exit(code === null ? 1 : code);
});
