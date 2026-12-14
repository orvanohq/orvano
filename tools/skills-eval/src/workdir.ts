// The attempt's folders (spec 0081, AC-4): a work folder outside the checkout holding the seed, the installed skills,
// `.mcp.json`, `.env.local` and the SDK overrides, plus the agent's own HOME, TMPDIR and bin.

import {
  chmodSync,
  copyFileSync,
  cpSync,
  existsSync,
  mkdirSync,
  readFileSync,
  symlinkSync,
  writeFileSync,
} from "node:fs";
import { basename, join } from "node:path";

import { run } from "./exec.ts";
import type { Provisioned } from "./provision.ts";
import type { Scenario } from "./scenario.ts";

export interface AttemptDirs {
  readonly root: string;
  readonly work: string;
  readonly home: string;
  readonly tmp: string;
  readonly bin: string;
  /** The CLI's own config folder (ORVANO_CONFIG_DIR), so a saved login never reaches the real one. */
  readonly config: string;
}

export function makeAttemptDirs(
  base: string,
  scenario: string,
  attempt: number,
  evalId: string,
): AttemptDirs {
  const root = join(base, `${scenario}-${attempt}-${evalId}`);
  const dirs = {
    root,
    work: join(root, "work"),
    home: join(root, "home"),
    tmp: join(root, "tmp"),
    bin: join(root, "bin"),
    config: join(root, "config"),
  };
  for (const dir of Object.values(dirs)) {
    mkdirSync(dir, { recursive: true });
  }
  return dirs;
}

const skipCopy = new Set([
  "node_modules",
  ".dart_tool",
  ".next",
  "build",
  "dist",
  ".git",
]);

function copyTree(
  from: string,
  to: string,
  skip: (name: string) => boolean = () => false,
): void {
  cpSync(from, to, {
    recursive: true,
    filter: (source) =>
      !skipCopy.has(basename(source)) && !skip(basename(source)),
  });
}

/** The SDKs of this checkout the work folder builds against (AC-4). */
export interface SdkPaths {
  /** The tarball packed from the built `sdks/ts/orvano`. */
  readonly tsTarball: string;
  readonly dartOrvano: string;
  readonly dartFlutter: string;
}

/** `.env.local` lines and their environment twins, resolved from the scenario's references. */
export function resolveEnvFile(
  scenario: Scenario,
  p: Provisioned,
  url: string,
): Record<string, string> {
  const out: Record<string, string> = {};
  for (const [name, ref] of Object.entries(scenario.envFile)) {
    const user = /^user:([a-z0-9]+):(email|password)$/.exec(ref);
    if (user !== null) {
      const found = p.users[user[1] ?? ""];
      if (found === undefined) {
        throw new Error(
          `env_file ${name} names user ${user[1] ?? ""}, who was not made`,
        );
      }
      out[name] = user[2] === "email" ? found.email : found.password;
    } else if (ref === "url") {
      out[name] = url;
    } else if (ref === "project") {
      out[name] = p.project;
    } else if (ref === "server_key") {
      out[name] = p.serverKey;
    } else if (ref === "eval_id") {
      out[name] = p.evalId;
    }
  }
  return out;
}

/** pnpm and Dart overrides so whatever `orvano` dependency the agent adds resolves to this checkout's SDKs. */
export function pinSdks(work: string, sdk: SdkPaths): void {
  if (existsSync(join(work, "package.json"))) {
    // pnpm reads overrides from pnpm-workspace.yaml (it ignores the old "pnpm" field of package.json).
    const settings = join(work, "pnpm-workspace.yaml");
    const text = existsSync(settings) ? readFileSync(settings, "utf8") : "";
    if (!/^overrides:/m.test(text)) {
      writeFileSync(
        settings,
        `${text.trimEnd()}${text === "" ? "" : "\n\n"}overrides:\n  orvano: "file:${sdk.tsTarball}"\n`,
      );
    }
  }
  const pubspec = join(work, "pubspec.yaml");
  if (existsSync(pubspec)) {
    let text = readFileSync(pubspec, "utf8");
    if (!/^dependency_overrides:/m.test(text)) {
      text = `${text.trimEnd()}\n\ndependency_overrides:\n  orvano:\n    path: ${sdk.dartOrvano}\n  orvano_flutter:\n    path: ${sdk.dartFlutter}\n`;
      writeFileSync(pubspec, text);
    }
  }
}

export interface PrepareInput {
  readonly scenario: Scenario;
  readonly dirs: AttemptDirs;
  readonly provisioned: Provisioned;
  readonly url: string;
  readonly cli: string;
  readonly sdk: SdkPaths;
  readonly golden: boolean;
  /**
   * A gate scenario (spec 0086, AC-8): the CLI and the SDK tarball are copied into the attempt, so nothing the agent
   * is given names the checkout or the output folder.
   */
  readonly isolate: boolean;
  /** `--no-skills` (spec 0086, AC-11): install no skill. */
  readonly noSkills: boolean;
  /** The environment for the CLI and `apply.sh` (the agent's, without the model key). */
  readonly env: Readonly<Record<string, string>>;
  readonly envFile: Readonly<Record<string, string>>;
}

/** Fills the work folder; answers the log of what it ran. */
export async function prepareWork(input: PrepareInput): Promise<string> {
  const { scenario, dirs, provisioned } = input;
  let log = "";
  if (scenario.seed !== null) {
    copyTree(scenario.seed, dirs.work);
  }
  let sdk = input.sdk;
  if (input.isolate) {
    copyFileSync(input.cli, join(dirs.bin, "orvano"));
    chmodSync(join(dirs.bin, "orvano"), 0o755);
    const vendor = join(dirs.root, "vendor");
    mkdirSync(vendor, { recursive: true });
    const tarball = join(vendor, basename(sdk.tsTarball));
    copyFileSync(sdk.tsTarball, tarball);
    sdk = { ...sdk, tsTarball: tarball };
  } else {
    symlinkSync(input.cli, join(dirs.bin, "orvano"));
  }

  const git = await run("git", ["init", "-q"], {
    cwd: dirs.work,
    env: input.env,
    timeoutMs: 60_000,
  });
  log += `git init: ${git.code}\n`;

  if (input.noSkills) {
    log += "orvano skills install: skipped (--no-skills baseline)\n";
  } else {
    const install = await run(
      input.cli,
      ["skills", "install", "--agent", "claude", "--dir", dirs.work],
      {
        cwd: dirs.work,
        env: input.env,
        timeoutMs: 120_000,
      },
    );
    log += `orvano skills install --agent claude (exit ${install.code}):\n${install.out}\n`;
    if (install.code !== 0) {
      throw new Error(
        `orvano skills install exited ${install.code}:\n${install.out}`,
      );
    }
  }

  writeFileSync(
    join(dirs.work, ".mcp.json"),
    `${JSON.stringify(
      {
        mcpServers: {
          orvano: {
            type: "http",
            url: `${input.url}/mcp`,
            headers: { Authorization: `Bearer ${provisioned.agentToken}` },
          },
        },
      },
      null,
      2,
    )}\n`,
  );
  if (Object.keys(input.envFile).length > 0) {
    const lines = Object.entries(input.envFile).map(
      ([name, value]) => `${name}=${value}`,
    );
    writeFileSync(join(dirs.work, ".env.local"), `${lines.join("\n")}\n`);
  }

  if (input.golden) {
    const solution = join(scenario.dir, "solution");
    copyTree(solution, dirs.work, (name) => name === "apply.sh");
  }
  pinSdks(dirs.work, sdk);

  if (input.golden && existsSync(join(scenario.dir, "solution", "apply.sh"))) {
    const applied = await run(
      "/bin/sh",
      [join(scenario.dir, "solution", "apply.sh")],
      {
        cwd: dirs.work,
        env: input.env,
        timeoutMs: 15 * 60_000,
      },
    );
    log += `solution/apply.sh (exit ${applied.code}):\n${applied.out}\n`;
    if (applied.code !== 0) {
      throw new Error(
        `solution/apply.sh exited ${applied.code}:\n${applied.out.slice(-4000)}`,
      );
    }
  }
  return log;
}
