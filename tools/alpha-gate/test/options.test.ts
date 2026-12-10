import assert from "node:assert/strict";
import { test } from "node:test";

import {
  GateInputError,
  releaseVersion,
  sdkSource,
  serverUrl,
  setupToken,
} from "../src/options.ts";

test("serverUrl takes an https origin and drops a trailing slash", () => {
  assert.equal(
    serverUrl("https://orvano.example.com/"),
    "https://orvano.example.com",
  );
  assert.equal(
    serverUrl("https://orvano.example.com:8443"),
    "https://orvano.example.com:8443",
  );
});

test("serverUrl takes exactly http://localhost for the local mode (spec 0040, AC-12)", () => {
  assert.equal(serverUrl("http://localhost"), "http://localhost");
  assert.equal(serverUrl("http://localhost/"), "http://localhost");
});

test("serverUrl refuses every other plain HTTP address", () => {
  for (const url of [
    "http://example.com",
    "http://127.0.0.1",
    "http://localhost:8080",
    "http://localhost.example.com",
    "ftp://localhost",
  ]) {
    assert.throws(() => serverUrl(url), GateInputError, url);
  }
});

test("serverUrl refuses a path, a query or credentials", () => {
  for (const url of [
    "https://orvano.example.com/v1",
    "https://orvano.example.com/?x=1",
    "https://user:pw@orvano.example.com",
    "not a url",
  ]) {
    assert.throws(() => serverUrl(url), GateInputError, url);
  }
});

test("releaseVersion takes the release script's versions only", () => {
  assert.equal(releaseVersion("0.3.0-alpha.3"), "0.3.0-alpha.3");
  assert.equal(releaseVersion("0.3.0-gate.local"), "0.3.0-gate.local");
  assert.equal(releaseVersion("1.0.0"), "1.0.0");
  for (const v of ["v0.3.0", "0.3", "01.0.0", "0.3.0-", "0.3.0+build"]) {
    assert.throws(() => releaseVersion(v), GateInputError, v);
  }
});

test("setupToken takes the server's alphabet and the recipe server-up.sh uses", () => {
  assert.equal(
    setupToken("0123456789ABCDEF0123456789ABCDEF"),
    "0123456789ABCDEF0123456789ABCDEF",
  );
  assert.throws(() => setupToken(undefined), GateInputError);
  assert.throws(() => setupToken("short"), GateInputError);
  assert.throws(() => setupToken("ILOU".repeat(8)), GateInputError);
  assert.throws(() => setupToken("abcdef".repeat(5)), GateInputError);
});

test("sdkSource reads a version or a packed file", () => {
  assert.deepEqual(sdkSource(undefined, "0.3.0-alpha.3"), {
    kind: "version",
    version: "0.3.0-alpha.3",
  });
  assert.deepEqual(sdkSource("/tmp/orvano-0.3.0-gate.local.tgz", "x"), {
    kind: "tarball",
    path: "/tmp/orvano-0.3.0-gate.local.tgz",
  });
  assert.deepEqual(sdkSource("0.3.0-alpha.4", "0.3.0-alpha.3"), {
    kind: "version",
    version: "0.3.0-alpha.4",
  });
  assert.throws(() => sdkSource("latest", "0.3.0-alpha.3"), GateInputError);
});
