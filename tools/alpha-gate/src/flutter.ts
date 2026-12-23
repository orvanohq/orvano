// The gate's Flutter app (spec 0102, AC-15): the files of `tools/alpha-gate/flutter`, copied out of the repo and pointed
// at the released `orvano_flutter`, or at the stamped packages of a dry run.

import { cpSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";

import { run } from "./exec.ts";
import type { FlutterSource } from "./options.ts";
import { StepFailure } from "./report.ts";

const marked = "  orvano_flutter: any # the runner writes this line\n";

/**
 * The app's pubspec with its SDK filled in. A folder needs an override for `orvano` too: the stamped `orvano_flutter`
 * asks for that version of it, which no registry has yet.
 */
export function rewritePubspec(text: string, source: FlutterSource): string {
  if (!text.includes(marked)) {
    throw new StepFailure(
      `flutter/pubspec.yaml has no line "${marked.trim()}".`,
    );
  }
  if (source.kind === "version") {
    return text.replace(marked, `  orvano_flutter: ${source.version}\n`);
  }
  const path = (name: string) => JSON.stringify(join(source.path, name));
  return `${text.replace(marked, `  orvano_flutter:\n    path: ${path("orvano_flutter")}\n`)}
dependency_overrides:
  orvano:
    path: ${path("orvano")}
`;
}

export function copyFlutterApp(
  repo: string,
  dest: string,
  source: FlutterSource,
): void {
  const from = join(repo, "tools/alpha-gate/flutter");
  mkdirSync(join(dest, "lib"), { recursive: true });
  cpSync(join(from, "test"), join(dest, "test"), { recursive: true });
  writeFileSync(
    join(dest, "pubspec.yaml"),
    rewritePubspec(readFileSync(join(from, "pubspec.yaml"), "utf8"), source),
  );
}

/** The first line of `flutter --version`, or undefined when this machine has no Flutter. */
export async function flutterVersion(): Promise<string | undefined> {
  try {
    const ran = await run("flutter", ["--version"]);
    return ran.code === 0
      ? (ran.stdout.split("\n").find((l) => l.startsWith("Flutter ")) ??
          "Flutter")
      : undefined;
  } catch {
    return undefined;
  }
}

/** The version a lock file holds for one package. */
export function lockedVersion(lock: string, name: string): string | undefined {
  const at = lock.indexOf(`\n  ${name}:\n`);
  return at < 0
    ? undefined
    : /\n {4}version: "([^"]+)"/.exec(lock.slice(at))?.[1];
}
