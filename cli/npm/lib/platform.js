"use strict";

// The platform table of spec 0077: which npm package carries the orvano binary for each Node platform and
// processor. Each entry matches one release archive (spec 0029). The launcher and the tests share this file.

const path = require("node:path");

const PLATFORMS = Object.freeze({
  "linux-x64": { pkg: "@orvano/cli-linux-x64", rid: "linux-x64", exe: "orvano" },
  "linux-arm64": { pkg: "@orvano/cli-linux-arm64", rid: "linux-arm64", exe: "orvano" },
  "darwin-arm64": { pkg: "@orvano/cli-darwin-arm64", rid: "osx-arm64", exe: "orvano" },
  "darwin-x64": { pkg: "@orvano/cli-darwin-x64", rid: "osx-x64", exe: "orvano" },
  "win32-x64": { pkg: "@orvano/cli-win32-x64", rid: "win-x64", exe: "orvano.exe" },
  "win32-arm64": { pkg: "@orvano/cli-win32-arm64", rid: "win-arm64", exe: "orvano.exe" },
});

const RELEASES = "https://github.com/orvanohq/orvano/releases";

const SUPPORTED = "Linux (glibc), macOS and Windows on x64 and arm64";

/** True on Linux with a C library other than glibc (musl on Alpine, for example). */
function isMusl(report) {
  const header = report && report.header;
  return !(header && header.glibcVersionRuntime);
}

/** The table key for this Node, or a key with a "-musl" suffix that the table never holds. */
function platformKey(platform, arch, musl) {
  return `${platform}-${arch}${platform === "linux" && musl ? "-musl" : ""}`;
}

/**
 * Finds the binary for a platform. `resolve` is require.resolve, replaced in the tests. Returns the binary's
 * path, or throws an Error whose message is the one line the launcher prints.
 */
function findBinary({ platform, arch, musl, resolve }) {
  const key = platformKey(platform, arch, musl);
  const entry = Object.prototype.hasOwnProperty.call(PLATFORMS, key) ? PLATFORMS[key] : undefined;
  if (!entry) {
    throw new Error(
      `there is no orvano build for ${key}. The npm package ships for ${SUPPORTED}; ` +
        `see ${RELEASES} for the release archives.`,
    );
  }
  let manifest;
  try {
    manifest = resolve(`${entry.pkg}/package.json`);
  } catch {
    throw new Error(
      `the package ${entry.pkg} is not installed. It is an optional dependency of @orvano/cli: ` +
        "install @orvano/cli again with optional dependencies (without --omit=optional or --no-optional).",
    );
  }
  return path.join(path.dirname(manifest), "bin", entry.exe);
}

/** The binary for the Node that runs this file. */
function currentBinary() {
  let musl = false;
  if (process.platform === "linux") {
    // The report would otherwise list the network interfaces, which is slow and needs none of it.
    process.report.excludeNetwork = true;
    musl = isMusl(process.report.getReport());
  }
  return findBinary({ platform: process.platform, arch: process.arch, musl, resolve: require.resolve });
}

module.exports = { PLATFORMS, RELEASES, isMusl, platformKey, findBinary, currentBinary };
