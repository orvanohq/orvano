import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";

import {
  migrationNotApplied,
  notesMigrationFile,
  rewriteNextConfig,
  rewritePackageJson,
  rewritePlaywrightConfig,
  sameTypes,
  sourceExports,
} from "../src/app.ts";
import { StepFailure } from "../src/report.ts";

const sample = join(import.meta.dirname, "../../../examples/next");
const read = (file: string) => readFileSync(join(sample, file), "utf8");

test("the sample's package.json gets orvano from npm or a packed file and keeps the rest", () => {
  const original = JSON.parse(read("package.json")) as {
    dependencies: Record<string, string>;
  };
  const fromNpm = JSON.parse(
    rewritePackageJson(read("package.json"), {
      kind: "version",
      version: "0.3.0-alpha.3",
    }),
  ) as { dependencies: Record<string, string> };
  assert.equal(fromNpm.dependencies.orvano, "0.3.0-alpha.3");
  assert.equal(fromNpm.dependencies.next, original.dependencies.next);
  const packed = JSON.parse(
    rewritePackageJson(read("package.json"), {
      kind: "tarball",
      path: "/x/orvano.tgz",
    }),
  ) as { dependencies: Record<string, string> };
  assert.equal(packed.dependencies.orvano, "file:/x/orvano.tgz");
});

test("a workspace or catalog range npm cannot install stops the copy", () => {
  const text = JSON.stringify({
    dependencies: { orvano: "workspace:*", other: "workspace:^" },
  });
  assert.throws(
    () => rewritePackageJson(text, { kind: "version", version: "1.0.0" }),
    StepFailure,
  );
});

test("the sample's next.config.ts loses transpilePackages and its comment, and nothing else", () => {
  const out = rewriteNextConfig(read("next.config.ts"));
  assert.doesNotMatch(out, /transpilePackages/);
  assert.doesNotMatch(out, /workspace's orvano package/);
  assert.match(out, /const config: NextConfig = \{/);
  assert.throws(() => rewriteNextConfig(out), StepFailure);
});

test("the sample's Playwright config runs npm instead of pnpm", () => {
  const out = rewritePlaywrightConfig(read("playwright.config.ts"));
  assert.match(
    out,
    /npm run build && npm run start -- -H 127\.0\.0\.1 -p 3100/,
  );
  assert.doesNotMatch(out, /pnpm/);
  assert.throws(() => rewritePlaywrightConfig(out), StepFailure);
});

test("sameTypes ignores only the first line", () => {
  const a = "// from schema version 1\nexport type A = 1;\n";
  assert.equal(
    sameTypes(a, "// from schema version 7\nexport type A = 1;\n"),
    true,
  );
  assert.equal(
    sameTypes(a, "// from schema version 1\r\nexport type A = 1;\r\n"),
    true,
  );
  assert.equal(
    sameTypes(a, "// from schema version 1\nexport type A = 2;\n"),
    false,
  );
});

test("the sample's migration file holds the SDK test server's notes table", () => {
  const file = JSON.parse(read(`orvano/migrations/${notesMigrationFile}`)) as {
    operations: { type: string; column?: string }[];
  };
  assert.deepEqual(Object.keys(file), ["operations"]);
  assert.deepEqual(
    file.operations.map(
      (o) => `${o.type}${o.column === undefined ? "" : ` ${o.column}`}`,
    ),
    ["create_table", "add_column title", "add_column done", "set_rules"],
  );
});

test("compiled exports with declaration files pass; a TypeScript source export is named", () => {
  const sdk = JSON.parse(
    readFileSync(
      join(import.meta.dirname, "../../../sdks/ts/orvano/package.json"),
      "utf8",
    ),
  ) as { publishConfig?: { exports?: unknown } };
  assert.deepEqual(
    sourceExports({
      ".": { types: "./dist/index.d.ts", default: "./dist/index.js" },
      "./next": {
        types: "./dist/next/server.d.ts",
        node: "./dist/next/server.js",
      },
    }),
    [],
  );
  assert.deepEqual(
    sourceExports({
      ".": "./src/index.ts",
      "./x": { types: "./dist/x.d.ts", default: "./lib/x.tsx" },
    }),
    ["./src/index.ts", "./lib/x.tsx"],
  );
  if (sdk.publishConfig?.exports !== undefined) {
    assert.deepEqual(sourceExports(sdk.publishConfig.exports), []);
  }
});

test("migrate status passes only when the file is applied and nothing is pending", () => {
  const status = (state: string, pending: number) =>
    JSON.stringify({
      project: { id: "prj_1", name: "todo" },
      schema_version: 1,
      pending,
      migrations: [{ file: notesMigrationFile, state, version: 1 }],
      remote_only: [],
    });
  assert.equal(
    migrationNotApplied(status("applied", 0), notesMigrationFile),
    undefined,
  );
  assert.match(
    migrationNotApplied(status("pending", 1), notesMigrationFile) ?? "",
    /is pending, not applied/,
  );
  assert.match(
    migrationNotApplied(status("applied", 2), notesMigrationFile) ?? "",
    /2 migrations are still pending/,
  );
  assert.match(
    migrationNotApplied(status("applied", 0), "other.json") ?? "",
    /other.json is not listed/,
  );
  assert.equal(
    migrationNotApplied("Applied.", notesMigrationFile),
    "the answer is not JSON",
  );
});
