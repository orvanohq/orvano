// The three entries' module graphs and directives (spec 0023, AC-1, AC-16, AC-17).

import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import { AuthService } from "../../src/generated/client/services/auth.ts";

const src = resolve(dirname(fileURLToPath(import.meta.url)), "../../src");

/** Every file and bare specifier an entry reaches through static imports; type only imports are erased, so skipped. */
function walk(entry: string): { files: Set<string>; packages: Set<string> } {
  const files = new Set<string>();
  const packages = new Set<string>();
  const visit = (file: string) => {
    if (files.has(file)) {
      return;
    }
    files.add(file);
    const text = readFileSync(file, "utf8");
    for (const match of text.matchAll(
      /^(?:import|export)\s(?!type\s)[^;]*?from\s+"([^"]+)"/gms,
    )) {
      const specifier = match[1]!;
      if (specifier.startsWith(".")) {
        visit(resolve(dirname(file), specifier));
      } else {
        packages.add(specifier);
      }
    }
  };
  visit(resolve(src, entry));
  return { files, packages };
}

function relative(files: Set<string>): string[] {
  return [...files].map((file) => file.slice(src.length + 1));
}

test("orvano/next/client reaches no Next server module and no server module of the package (AC-1)", () => {
  const { files, packages } = walk("next/client.ts");

  assert.deepEqual([...packages].sort(), ["next/navigation.js", "react"]);
  for (const file of relative(files)) {
    assert.ok(
      file.startsWith("next/client") ||
        file.startsWith("react/") ||
        file.startsWith("core/") ||
        file.startsWith("generated/client/"),
      `client entry reaches ${file}`,
    );
  }
});

test("orvano/react reaches React and the core only (spec 0048, AC-17)", () => {
  const { files, packages } = walk("react.ts");

  assert.deepEqual([...packages].sort(), ["react"]);
  for (const file of relative(files)) {
    assert.ok(
      file === "react.ts" ||
        file.startsWith("react/") ||
        file.startsWith("core/"),
      `orvano/react reaches ${file}`,
    );
  }
});

test("orvano/next/proxy reaches no React and no client module (AC-1)", () => {
  const { files, packages } = walk("next/proxy.ts");

  assert.deepEqual([...packages].filter((p) => !p.startsWith("node:")).sort(), [
    "next/server.js",
  ]);
  for (const file of relative(files)) {
    assert.ok(!file.startsWith("next/client"), `proxy reaches ${file}`);
    assert.ok(!file.endsWith("provider.ts"), `proxy reaches ${file}`);
  }
});

test("every Next import uses a file specifier (AC-1)", () => {
  for (const entry of ["next/server.ts", "next/proxy.ts", "next/client.ts"]) {
    for (const specifier of walk(entry).packages) {
      if (specifier.startsWith("next")) {
        assert.match(specifier, /^next\/(headers|server|navigation)\.js$/);
      }
    }
  }
});

test("the client modules start with the use client directive (AC-16)", () => {
  for (const file of [
    "next/client.ts",
    "next/client/provider-client.ts",
    "react.ts",
    "react/hooks.ts",
  ]) {
    const text = readFileSync(resolve(src, file), "utf8");
    assert.ok(text.startsWith('"use client";'), file);
  }
});

test("the operations the helpers call exist in the generated client (spec 0023, API surface)", () => {
  const text = readFileSync(
    resolve(src, "generated/client/services/auth.ts"),
    "utf8",
  );
  for (const operation of [
    "auth.refresh_session",
    "auth.get_session",
    "auth.end_session",
    "auth.end_sessions",
    "auth.sign_in_with_magic_link",
    "auth.verify_email",
  ]) {
    assert.ok(text.includes(`operation: "${operation}"`), operation);
  }
  assert.equal(typeof AuthService.prototype.refreshSession, "function");
});

test("importing the server and proxy entries outside a request does not throw (AC-16)", async () => {
  const server = await import("../../src/next/server.ts");
  const proxy = await import("../../src/next/proxy.ts");
  assert.equal(typeof server.createServerClient, "function");
  assert.equal(typeof server.createRouteHandlers, "function");
  assert.equal(typeof server.OrvanoProvider, "function");
  assert.equal(typeof proxy.orvanoProxy, "function");
});
