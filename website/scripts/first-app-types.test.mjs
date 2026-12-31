import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { cp, mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import path from "node:path";
import { after, before, test } from "node:test";
import { fileURLToPath } from "node:url";

// Spec 0104, AC-12: the first app guide says `npx tsc` finds a misspelled column. This runs that check on the files
// the guide shows, with the guide's own tsconfig.json.
const website = path.join(path.dirname(fileURLToPath(import.meta.url)), "..");
const guide = path.join(website, "samples", "typescript", "first-app");
const tsc = path.join(
  path.dirname(
    createRequire(import.meta.url).resolve("typescript/package.json"),
  ),
  "bin",
  "tsc",
);

let folder;
before(async () => {
  // Under website/, so `orvano` and `@types/node` resolve, in Astro's ignored folder, so lint and Git never see it.
  await mkdir(path.join(website, ".astro"), { recursive: true });
  folder = await mkdtemp(path.join(website, ".astro", "first-app-"));
  await cp(guide, folder, { recursive: true });
});
after(() => rm(folder, { recursive: true, force: true }));

async function check(from, to) {
  const code = await readFile(path.join(guide, "first-app.ts"), "utf8");
  assert.ok(code.includes(from), `first-app.ts no longer holds ${from}`);
  await writeFile(path.join(folder, "first-app.ts"), code.replace(from, to));
  return spawnSync(process.execPath, [tsc], { cwd: folder, encoding: "utf8" });
}

test("the guide's program passes the guide's type check", async () => {
  const { status, stdout } = await check("Buy milk", "Buy milk");
  assert.equal(stdout, "");
  assert.equal(status, 0);
});

test("a misspelled column in an insert fails, as the guide says", async () => {
  const { status, stdout } = await check(
    'title: "Buy milk"',
    'titel: "Buy milk"',
  );
  assert.notEqual(status, 0);
  assert.match(stdout, /first-app\.ts.*'titel' does not exist/);
});

test("a misspelled column in a select fails too", async () => {
  const { status, stdout } = await check('"title, done"', '"title, dome"');
  assert.notEqual(status, 0);
  assert.match(stdout, /dome/);
});
