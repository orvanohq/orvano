"use strict";

// The platform table and lookup (spec 0077, AC-1, AC-2). Run: node --test cli/npm/test/

const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { PLATFORMS, isMusl, platformKey, findBinary } = require("../lib/platform.js");

const found = (request) => path.join("/nm", request);
const missing = () => {
  throw Object.assign(new Error("Cannot find module"), { code: "MODULE_NOT_FOUND" });
};

test("the table covers the six release archives and nothing else", () => {
  assert.deepEqual(Object.keys(PLATFORMS).sort(), [
    "darwin-arm64",
    "darwin-x64",
    "linux-arm64",
    "linux-x64",
    "win32-arm64",
    "win32-x64",
  ]);
  assert.deepEqual(Object.values(PLATFORMS).map((p) => p.rid).sort(), [
    "linux-arm64",
    "linux-x64",
    "osx-arm64",
    "osx-x64",
    "win-arm64",
    "win-x64",
  ]);
  for (const [key, entry] of Object.entries(PLATFORMS)) {
    assert.equal(entry.pkg, `@orvano/cli-${key}`);
    assert.equal(entry.exe, key.startsWith("win32-") ? "orvano.exe" : "orvano");
  }
});

test("each platform resolves its own package's binary", () => {
  const cases = [
    ["linux", "x64", "@orvano/cli-linux-x64", "orvano"],
    ["linux", "arm64", "@orvano/cli-linux-arm64", "orvano"],
    ["darwin", "arm64", "@orvano/cli-darwin-arm64", "orvano"],
    ["darwin", "x64", "@orvano/cli-darwin-x64", "orvano"],
    ["win32", "x64", "@orvano/cli-win32-x64", "orvano.exe"],
    ["win32", "arm64", "@orvano/cli-win32-arm64", "orvano.exe"],
  ];
  for (const [platform, arch, pkg, exe] of cases) {
    const requested = [];
    const binary = findBinary({
      platform,
      arch,
      musl: false,
      resolve: (request) => {
        requested.push(request);
        return found(request);
      },
    });
    assert.deepEqual(requested, [`${pkg}/package.json`]);
    assert.equal(binary, path.join("/nm", pkg, "bin", exe));
  }
});

test("musl is only a Linux concern", () => {
  assert.equal(platformKey("linux", "x64", true), "linux-x64-musl");
  assert.equal(platformKey("darwin", "arm64", true), "darwin-arm64");
  assert.equal(isMusl({ header: { glibcVersionRuntime: "2.39" } }), false);
  assert.equal(isMusl({ header: {} }), true);
  assert.equal(isMusl(undefined), true);
});

test("an unsupported platform names what it found, the supported list and the releases page", () => {
  for (const [platform, arch, musl, key] of [
    ["linux", "x64", true, "linux-x64-musl"],
    ["freebsd", "x64", false, "freebsd-x64"],
    ["win32", "ia32", false, "win32-ia32"],
    ["__proto__", "x", false, "__proto__-x"],
  ]) {
    assert.throws(
      () => findBinary({ platform, arch, musl, resolve: found }),
      (error) => {
        assert.match(error.message, new RegExp(`no orvano build for ${key.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}\\.`));
        assert.match(error.message, /Linux \(glibc\), macOS and Windows on x64 and arm64/);
        assert.match(error.message, /https:\/\/github\.com\/orvanohq\/orvano\/releases/);
        assert.doesNotMatch(error.message, /\n/);
        return true;
      },
    );
  }
});

test("a supported platform without its package says to install the optional dependencies", () => {
  assert.throws(
    () => findBinary({ platform: "linux", arch: "arm64", musl: false, resolve: missing }),
    (error) => {
      assert.match(error.message, /the package @orvano\/cli-linux-arm64 is not installed/);
      assert.match(error.message, /optional dependencies/);
      assert.match(error.message, /--omit=optional/);
      assert.doesNotMatch(error.message, /\n/);
      return true;
    },
  );
});
