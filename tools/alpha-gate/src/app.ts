// The todo app (spec 0040, AC-8, AC-9, AC-11): the Next.js sample copied out of the repo and edited, in the copy
// only, to install the published orvano package with npm.

import { copyFileSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";

import { runOk } from "./exec.ts";
import type { SdkSource } from "./options.ts";
import { StepFailure } from "./report.ts";

/** Copies the files git tracks, or would track, under `examples/next` into `dest`. */
export async function copySample(repo: string, dest: string): Promise<number> {
  const listed = await runOk(
    "git",
    [
      "ls-files",
      "--cached",
      "--others",
      "--exclude-standard",
      "-z",
      "examples/next",
    ],
    { cwd: repo },
  );
  const files = listed.stdout.split("\0").filter((f) => f !== "");
  if (files.length === 0) {
    throw new StepFailure("git lists no file under examples/next.");
  }
  for (const file of files) {
    const target = join(dest, file.slice("examples/next/".length));
    mkdirSync(dirname(target), { recursive: true });
    copyFileSync(join(repo, file), target);
  }
  return files.length;
}

/** The sample's package.json with `orvano` from npm or a packed file, and no workspace protocol left. */
export function rewritePackageJson(text: string, sdk: SdkSource): string {
  const pkg = JSON.parse(text) as {
    dependencies?: Record<string, string>;
    devDependencies?: Record<string, string>;
  };
  if (pkg.dependencies?.orvano === undefined) {
    throw new StepFailure(
      "The sample's package.json has no orvano dependency.",
    );
  }
  pkg.dependencies.orvano =
    sdk.kind === "version" ? sdk.version : `file:${sdk.path}`;
  for (const deps of [pkg.dependencies, pkg.devDependencies]) {
    for (const [name, range] of Object.entries(deps ?? {})) {
      if (range.startsWith("workspace:") || range.startsWith("catalog:")) {
        throw new StepFailure(
          `The sample's ${name} uses ${range}, which npm cannot install outside the workspace.`,
        );
      }
    }
  }
  return `${JSON.stringify(pkg, null, 2)}\n`;
}

/** Drops `transpilePackages`: the published package ships compiled JavaScript. */
export function rewriteNextConfig(text: string): string {
  const out = text
    .replace(/^[ \t]*\/\/[^\n]*\n(?=[ \t]*transpilePackages)/m, "")
    .replace(/^[ \t]*transpilePackages:[^\n]*\n/m, "");
  if (out === text || out.includes("transpilePackages")) {
    throw new StepFailure(
      "next.config.ts has no single transpilePackages line to remove.",
    );
  }
  return out;
}

/** Points Playwright's web server at npm instead of pnpm. */
export function rewritePlaywrightConfig(text: string): string {
  const from = `command: "pnpm build && pnpm start -H 127.0.0.1 -p 3100",`;
  if (!text.includes(from)) {
    throw new StepFailure(`playwright.config.ts has no line ${from}`);
  }
  return text.replace(
    from,
    `command: "npm run build && npm run start -- -H 127.0.0.1 -p 3100",`,
  );
}

export function prepareCopy(dir: string, sdk: SdkSource): void {
  const edit = (file: string, change: (text: string) => string): void => {
    const path = join(dir, file);
    writeFileSync(path, change(readFileSync(path, "utf8")));
  };
  edit("package.json", (t) => rewritePackageJson(t, sdk));
  edit("next.config.ts", rewriteNextConfig);
  edit("playwright.config.ts", rewritePlaywrightConfig);
}

/** Whether two `orvano types` files say the same after their first line (the line naming the schema version). */
export function sameTypes(a: string, b: string): boolean {
  const body = (text: string) =>
    text.replace(/\r\n/g, "\n").split("\n").slice(1).join("\n");
  return body(a) === body(b);
}

/** The sample's migration file, which the gate applies with the CLI (AC-8). */
export const notesMigrationFile = "20261209000000_notes.json";

/**
 * The export targets of an installed package that are TypeScript sources rather than compiled files: a `.ts` or
 * `.tsx` file that is not a declaration (`.d.ts`), or anything under `src/`. The published `orvano` must have none,
 * since the copied app no longer transpiles it (AC-9).
 */
export function sourceExports(exports: unknown): string[] {
  const targets: string[] = [];
  const walk = (value: unknown): void => {
    if (typeof value === "string") targets.push(value);
    else if (value && typeof value === "object")
      Object.values(value).forEach(walk);
  };
  walk(exports);
  return targets.filter(
    (t) => t.includes("/src/") || (/\.tsx?$/.test(t) && !/\.d\.tsx?$/.test(t)),
  );
}

/**
 * Why `orvano db migrate status --json` does not show `file` applied with nothing pending, or undefined when it does.
 * The answer is `{ pending, migrations: [{ file, state }] }` (spec 0031).
 */
export function migrationNotApplied(
  statusJson: string,
  file: string,
): string | undefined {
  let status: unknown;
  try {
    status = JSON.parse(statusJson);
  } catch {
    return "the answer is not JSON";
  }
  if (!status || typeof status !== "object")
    return "the answer is not an object";
  const { pending, migrations } = status as {
    pending?: unknown;
    migrations?: unknown;
  };
  if (!Array.isArray(migrations)) return "the answer has no migrations list";
  const entry = (migrations as { file?: unknown; state?: unknown }[]).find(
    (m) => m.file === file,
  );
  if (!entry) return `${file} is not listed`;
  if (entry.state !== "applied")
    return `${file} is ${String(entry.state)}, not applied`;
  if (pending !== 0) return `${String(pending)} migrations are still pending`;
  return undefined;
}
