// secrets.json holds the admin password, session and tokens (spec 0040, AC-4): owner only, always.
import assert from "node:assert/strict";
import { chmodSync, mkdtempSync, rmSync, statSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";

import { renderCalls } from "../src/mcp.ts";
import { readSecrets, writeSecrets, type Secrets } from "../src/run.ts";

const secrets: Secrets = {
  url: "http://localhost",
  admin_email: "gate-admin@gate.example.com",
  admin_password: "pw",
};

test(
  "secrets.json is written mode 600, even over a file that was readable by others (AC-4)",
  {
    skip: process.platform === "win32" ? "no POSIX modes on Windows" : false,
  },
  () => {
    const dir = mkdtempSync(join(tmpdir(), "alpha-gate-secrets-"));
    try {
      writeSecrets(dir, secrets);
      assert.equal(statSync(join(dir, "secrets.json")).mode & 0o777, 0o600);
      chmodSync(join(dir, "secrets.json"), 0o644);
      writeSecrets(dir, { ...secrets, admin_password: "pw2" });
      assert.equal(statSync(join(dir, "secrets.json")).mode & 0o777, 0o600);
      assert.equal(readSecrets(dir).admin_password, "pw2");
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  },
);

test("readSecrets names the folder when it holds no secrets.json", () => {
  const dir = mkdtempSync(join(tmpdir(), "alpha-gate-secrets-"));
  try {
    assert.throws(
      () => readSecrets(dir),
      /No secrets\.json in .*pass the --out folder/,
    );
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test("the MCP transcript numbers each call with its arguments, result and a one line summary (AC-10)", () => {
  assert.equal(
    renderCalls([
      {
        tool: "describe_schema",
        args: {},
        isError: false,
        summary: '{"version":2,\n  "tables":[]}',
      },
      {
        tool: "apply_migration",
        args: { id: "mig_1" },
        isError: true,
        summary: "mcp.argument_invalid",
      },
    ]),
    [
      '1. `describe_schema` {} -> ok: {"version":2, "tables":[]}',
      '2. `apply_migration` {"id":"mig_1"} -> error: mcp.argument_invalid',
    ].join("\n"),
  );
});
