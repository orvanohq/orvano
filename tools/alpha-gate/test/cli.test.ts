import assert from "node:assert/strict";
import { test } from "node:test";

import { cliArchiveName, cliBinaryPath, hostRid, sumFor } from "../src/cli.ts";
import { StepFailure } from "../src/report.ts";

test("hostRid maps Node's platform and arch to the release's six runtime identifiers", () => {
  assert.equal(hostRid("darwin", "arm64"), "osx-arm64");
  assert.equal(hostRid("darwin", "x64"), "osx-x64");
  assert.equal(hostRid("linux", "x64"), "linux-x64");
  assert.equal(hostRid("linux", "arm64"), "linux-arm64");
  assert.equal(hostRid("win32", "x64"), "win-x64");
  assert.equal(hostRid("win32", "arm64"), "win-arm64");
  assert.throws(() => hostRid("freebsd", "x64"), StepFailure);
  assert.throws(() => hostRid("linux", "ia32"), StepFailure);
});

test("the archive and binary names follow release.yml", () => {
  assert.equal(
    cliArchiveName("0.3.0-alpha.3", "osx-arm64"),
    "orvano-cli-0.3.0-alpha.3-osx-arm64.tar.gz",
  );
  assert.equal(
    cliArchiveName("0.3.0-alpha.3", "win-x64"),
    "orvano-cli-0.3.0-alpha.3-win-x64.zip",
  );
  assert.match(
    cliBinaryPath("/d", "0.3.0-alpha.3", "linux-x64"),
    /orvano-cli-0\.3\.0-alpha\.3-linux-x64[/\\]orvano$/,
  );
  assert.match(cliBinaryPath("/d", "0.3.0-alpha.3", "win-x64"), /orvano\.exe$/);
});

test("sumFor reads sha256sum output in text and binary mode", () => {
  const a = "a".repeat(64);
  const b = "b".repeat(64);
  const sums = `${a}  orvano-deploy-0.3.0.tar.gz\n${b} *orvano-cli-0.3.0-osx-arm64.tar.gz\n`;
  assert.equal(sumFor(sums, "orvano-deploy-0.3.0.tar.gz"), a);
  assert.equal(sumFor(sums, "orvano-cli-0.3.0-osx-arm64.tar.gz"), b);
  assert.equal(sumFor(sums, "orvano-cli-0.3.0-osx-x64.tar.gz"), undefined);
});
