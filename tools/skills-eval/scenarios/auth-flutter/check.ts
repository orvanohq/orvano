// The Flutter auth scenario (spec 0081): with no device, the build (analyze and the app's own tests) and what lib/
// uses decide: orvano_flutter, OrvanoProvider, AuthStateBuilder, password sign in and up, and sign out.

import { globSync, readFileSync } from "node:fs";
import { join } from "node:path";

import type { CheckContext } from "../../src/checks.ts";

export default function check(t: CheckContext): Promise<void> {
  const files = globSync("lib/**/*.dart", { cwd: t.dir });
  const source = files
    .map((file) => readFileSync(join(t.dir, file), "utf8"))
    .join("\n");
  t.expect(
    "uses_orvano_flutter",
    /import\s+['"]package:orvano_flutter\//.test(source),
    "lib/ imports package:orvano_flutter/",
  );
  const uses = (name: string, pattern: RegExp): void => {
    t.expect(
      name,
      pattern.test(source),
      `lib/ ${pattern.test(source) ? "uses" : "does not use"} ${pattern.source}`,
    );
  };
  uses("initialize", /OrvanoFlutter\.initialize\(/);
  uses("provider", /\bOrvanoProvider\b/);
  uses("auth_state_builder", /\bAuthStateBuilder\b/);
  uses("sign_in", /\.signInWithPassword\(/);
  uses("sign_up", /\.signUpWithPassword\(/);
  uses("sign_out", /\.signOut\(/);
  uses("dart_define", /String\.fromEnvironment\(\s*['"]ORVANO_URL['"]/);
  const counter = readFileSync(join(t.dir, "pubspec.yaml"), "utf8");
  t.expect(
    "dependency",
    /^\s+orvano_flutter:/m.test(counter),
    "pubspec.yaml depends on orvano_flutter",
  );
  return Promise.resolve();
}
