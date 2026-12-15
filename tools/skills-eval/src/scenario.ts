// The strict scenario.json reader and the skill coverage check (spec 0081, AC-1). A member the format does not have, a
// wrong type or a missing required member stops the run before any agent starts, naming the file and the JSON path.

import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";

export interface Caps {
  readonly turns: number;
  readonly minutes: number;
  readonly usd: number;
}

export type SetupStep =
  | { readonly migrate: readonly Record<string, unknown>[] }
  | {
      readonly rows: {
        readonly table: string;
        readonly as: string;
        readonly values: readonly Record<string, unknown>[];
      };
    }
  | { readonly bucket: Record<string, unknown> };

export interface Setup {
  readonly users: readonly string[];
  readonly steps: readonly SetupStep[];
}

/** A gate scenario's rule (spec 0086, AC-1): run `runs` times, pass when at least `passes` runs passed. */
export interface Gate {
  readonly runs: number;
  readonly passes: number;
}

export interface Scenario {
  readonly name: string;
  readonly dir: string;
  readonly skill: string | null;
  /** The seed folder's absolute path, or null for "none". */
  readonly seed: string | null;
  readonly setup: Setup;
  readonly agentAdmin: boolean;
  /** The attempt's CLI is signed in with a member's login, as a person's would be; ORVANO_TOKEN is then unset. */
  readonly agentLogin: boolean;
  readonly env: Readonly<Record<string, string>>;
  /** `.env.local` lines: name to reference (url, project, server_key, eval_id, user:<name>:email|password). */
  readonly envFile: Readonly<Record<string, string>>;
  readonly caps: Caps;
  readonly attempts: number;
  /** Set for a gate scenario (spec 0086): `skill` is null and `attempts` is not used. */
  readonly gate: Gate | null;
  readonly build: readonly string[];
  readonly buildMinutes: number;
  readonly start: string | null;
  readonly clientPaths: readonly string[];
  readonly prompt: string;
}

export class ScenarioError extends Error {}

type Json = unknown;

class Reader {
  readonly problems: string[] = [];
  readonly file: string;

  constructor(file: string) {
    this.file = file;
  }

  fail(path: string, message: string): void {
    this.problems.push(`${this.file} ${path}: ${message}`);
  }

  object(
    value: Json,
    path: string,
    allowed: readonly string[],
    required: readonly string[],
  ): Record<string, Json> | undefined {
    if (typeof value !== "object" || value === null || Array.isArray(value)) {
      this.fail(path, "must be an object");
      return undefined;
    }
    const record = value as Record<string, Json>;
    for (const key of Object.keys(record)) {
      if (!allowed.includes(key)) {
        this.fail(`${path}.${key}`, "is not a member of the format");
      }
    }
    for (const key of required) {
      if (!(key in record)) {
        this.fail(`${path}.${key}`, "is required");
      }
    }
    return record;
  }

  string(value: Json, path: string, pattern?: RegExp): string | undefined {
    if (typeof value !== "string" || value.length === 0) {
      this.fail(path, "must be a non empty string");
      return undefined;
    }
    if (pattern !== undefined && !pattern.test(value)) {
      this.fail(path, `must match ${pattern.source}`);
      return undefined;
    }
    return value;
  }

  number(
    value: Json,
    path: string,
    min: number,
    max: number,
    integer: boolean,
  ): number | undefined {
    if (
      typeof value !== "number" ||
      !Number.isFinite(value) ||
      (integer && !Number.isInteger(value))
    ) {
      this.fail(path, integer ? "must be an integer" : "must be a number");
      return undefined;
    }
    if (value < min || value > max) {
      this.fail(path, `must be between ${min} and ${max}`);
      return undefined;
    }
    return value;
  }

  strings(value: Json, path: string): string[] {
    if (!Array.isArray(value)) {
      this.fail(path, "must be an array of strings");
      return [];
    }
    const out: string[] = [];
    value.forEach((item, i) => {
      const s = this.string(item, `${path}[${i}]`);
      if (s !== undefined) {
        out.push(s);
      }
    });
    return out;
  }
}

const namePattern = /^[a-z][a-z0-9-]{0,40}$/;
const userPattern = /^[a-z][a-z0-9]{0,15}$/;
const envNamePattern = /^[A-Z][A-Z0-9_]*$/;
/** Names the runner sets itself (AC-6); a scenario may not set them. */
export const reservedEnv: ReadonlySet<string> = new Set([
  "PATH",
  "HOME",
  "TMPDIR",
  "LANG",
  "CI",
  "TERM",
  "NO_COLOR",
  "PORT",
  "ORVANO_URL",
  "ORVANO_PROJECT",
  "ORVANO_TOKEN",
  "ORVANO_EVAL_ID",
  "ANTHROPIC_API_KEY",
  "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC",
]);
const envRefPattern =
  /^(url|project|server_key|eval_id|user:[a-z][a-z0-9]{0,15}:(email|password))$/;
// A value with a credential shape never belongs in a scenario file.
const credentialShape =
  /\b(or[kalrcef]_|whsec_|sk-ant-|gh[pousr]_|github_pat_)|eyJ[A-Za-z0-9_-]+\./;

function readSetup(r: Reader, value: Json, users: string[]): Setup {
  if (value === undefined) {
    return { users: [], steps: [] };
  }
  const o = r.object(value, "$.setup", ["users", "steps"], []);
  if (o === undefined) {
    return { users: [], steps: [] };
  }
  if (o.users !== undefined) {
    for (const [i, u] of r.strings(o.users, "$.setup.users").entries()) {
      if (!userPattern.test(u)) {
        r.fail(`$.setup.users[${i}]`, `must match ${userPattern.source}`);
      } else if (users.includes(u)) {
        r.fail(`$.setup.users[${i}]`, "repeats");
      } else {
        users.push(u);
      }
    }
  }
  const steps: SetupStep[] = [];
  if (o.steps !== undefined) {
    if (!Array.isArray(o.steps)) {
      r.fail("$.setup.steps", "must be an array");
    } else {
      o.steps.forEach((step: Json, i) => {
        const path = `$.setup.steps[${i}]`;
        const s = r.object(step, path, ["migrate", "rows", "bucket"], []);
        if (s === undefined) {
          return;
        }
        const keys = Object.keys(s);
        if (keys.length !== 1) {
          r.fail(path, "must hold exactly one of migrate, rows, bucket");
          return;
        }
        if (s.migrate !== undefined) {
          if (!Array.isArray(s.migrate) || s.migrate.length === 0) {
            r.fail(
              `${path}.migrate`,
              "must be a non empty array of migration operations",
            );
            return;
          }
          steps.push({ migrate: s.migrate as Record<string, unknown>[] });
        } else if (s.rows !== undefined) {
          const rows = r.object(
            s.rows,
            `${path}.rows`,
            ["table", "as", "values"],
            ["table", "values"],
          );
          if (rows === undefined) {
            return;
          }
          const table = r.string(rows.table, `${path}.rows.table`);
          const as =
            rows.as === undefined
              ? "server"
              : r.string(rows.as, `${path}.rows.as`);
          if (as !== undefined && as !== "server" && !users.includes(as)) {
            r.fail(
              `${path}.rows.as`,
              `must be "server" or a user of setup.users`,
            );
          }
          if (!Array.isArray(rows.values) || rows.values.length === 0) {
            r.fail(
              `${path}.rows.values`,
              "must be a non empty array of row objects",
            );
            return;
          }
          if (table !== undefined && as !== undefined) {
            steps.push({
              rows: {
                table,
                as,
                values: rows.values as Record<string, unknown>[],
              },
            });
          }
        } else if (s.bucket !== undefined) {
          const b = r.object(
            s.bucket,
            `${path}.bucket`,
            ["name", "max_file_size", "allowed_mime_types", "public", "rules"],
            ["name"],
          );
          if (b !== undefined) {
            steps.push({ bucket: b });
          }
        }
      });
    }
  }
  return { users, steps };
}

// env_file may name these reserved variables only with the reference that gives the runner's own value, so a
// script that reads .env.local finds them too.
const envFilePinned: Readonly<Record<string, string>> = {
  ORVANO_URL: "url",
  ORVANO_PROJECT: "project",
};

function readEnv(
  r: Reader,
  value: Json,
  path: string,
  pinned: Readonly<Record<string, string>> = {},
): Record<string, string> {
  const out: Record<string, string> = {};
  if (value === undefined) {
    return out;
  }
  const e = r.object(
    value,
    path,
    typeof value === "object" && value !== null ? Object.keys(value) : [],
    [],
  );
  for (const [key, v] of Object.entries(e ?? {})) {
    if (!envNamePattern.test(key)) {
      r.fail(`${path}.${key}`, `the name must match ${envNamePattern.source}`);
    } else if (reservedEnv.has(key) && pinned[key] !== v) {
      r.fail(
        `${path}.${key}`,
        pinned[key] === undefined
          ? "is set by the runner"
          : `is set by the runner; in env_file it may only be "${pinned[key]}"`,
      );
    } else {
      const text = r.string(v, `${path}.${key}`);
      if (text !== undefined) {
        out[key] = text;
      }
    }
  }
  return out;
}

/** Reads one scenario folder; throws ScenarioError listing every problem. */
export function readScenario(
  dir: string,
  name: string,
  seedsDir: string,
  /** The skill folder names, for a gate scenario's prompt rule (spec 0086, AC-2). */
  skills: readonly string[] = [],
): Scenario {
  const file = join(dir, "scenario.json");
  const r = new Reader(`scenarios/${name}/scenario.json`);
  if (!namePattern.test(name)) {
    r.fail("$", `the folder name must match ${namePattern.source}`);
  }
  let json: Json;
  try {
    json = JSON.parse(readFileSync(file, "utf8")) as Json;
  } catch (error) {
    throw new ScenarioError(`${r.file}: ${(error as Error).message}`);
  }
  if (credentialShape.test(JSON.stringify(json))) {
    r.fail("$", "holds a value shaped like a credential");
  }
  const o =
    r.object(
      json,
      "$",
      [
        "$comment",
        "skill",
        "seed",
        "setup",
        "agent_admin",
        "agent_login",
        "env",
        "env_file",
        "caps",
        "attempts",
        "gate",
        "build",
        "build_minutes",
        "start",
        "client_paths",
      ],
      ["skill", "seed", "caps", "build", "client_paths"],
    ) ?? {};

  let skill: string | null = null;
  if (o.skill !== null && o.skill !== undefined) {
    skill = r.string(o.skill, "$.skill", /^orvano-[a-z0-9-]+$/) ?? null;
  }
  let seed: string | null = null;
  if (o.seed !== undefined && o.seed !== "none") {
    const seedName = r.string(o.seed, "$.seed", namePattern);
    if (seedName !== undefined) {
      seed = join(seedsDir, seedName);
      if (!existsSync(seed) || !statSync(seed).isDirectory()) {
        r.fail("$.seed", `names seeds/${seedName}, which does not exist`);
      }
    }
  }
  const users: string[] = [];
  const setup = readSetup(r, o.setup, users);

  let agentAdmin = false;
  if (o.agent_admin !== undefined) {
    if (typeof o.agent_admin !== "boolean") {
      r.fail("$.agent_admin", "must be a boolean");
    } else {
      agentAdmin = o.agent_admin;
    }
  }
  let agentLogin = false;
  if (o.agent_login !== undefined) {
    if (typeof o.agent_login !== "boolean") {
      r.fail("$.agent_login", "must be a boolean");
    } else {
      agentLogin = o.agent_login;
    }
  }
  const env = readEnv(r, o.env, "$.env");
  const envFile = readEnv(r, o.env_file, "$.env_file", envFilePinned);
  for (const [key, ref] of Object.entries(envFile)) {
    if (!envRefPattern.test(ref)) {
      r.fail(
        `$.env_file.${key}`,
        `must be a reference matching ${envRefPattern.source}`,
      );
      continue;
    }
    const user = /^user:([a-z0-9]+):/.exec(ref)?.[1];
    if (user !== undefined && !setup.users.includes(user)) {
      r.fail(
        `$.env_file.${key}`,
        `names user ${user}, who is not in setup.users`,
      );
    }
  }

  const c =
    r.object(
      o.caps,
      "$.caps",
      ["turns", "minutes", "usd"],
      ["turns", "minutes", "usd"],
    ) ?? {};
  let gate: Gate | null = null;
  if (o.gate !== undefined) {
    const g = r.object(
      o.gate,
      "$.gate",
      ["runs", "passes"],
      ["runs", "passes"],
    );
    if (g !== undefined) {
      const runs = r.number(g.runs, "$.gate.runs", 1, 5, true);
      const passes =
        runs === undefined
          ? undefined
          : r.number(g.passes, "$.gate.passes", 1, runs, true);
      if (runs !== undefined && passes !== undefined) {
        gate = { runs, passes };
      }
    }
    if (skill !== null || o.skill === undefined) {
      r.fail("$.gate", "is only allowed with skill: null");
    }
    if (o.attempts !== undefined) {
      r.fail(
        "$.attempts",
        "is not allowed beside gate (a gate runs gate.runs times)",
      );
    }
  }
  // A gate scenario builds a whole app, so its caps may reach further (spec 0086, AC-1).
  const wide = o.gate !== undefined;
  const caps: Caps = {
    turns: r.number(c.turns, "$.caps.turns", 1, wide ? 400 : 200, true) ?? 1,
    minutes:
      r.number(c.minutes, "$.caps.minutes", 1, wide ? 90 : 60, true) ?? 1,
    usd: r.number(c.usd, "$.caps.usd", 0.05, wide ? 5 : 1, false) ?? 0.05,
  };
  const attempts =
    o.attempts === undefined
      ? 2
      : (r.number(o.attempts, "$.attempts", 1, 3, true) ?? 1);
  const build = r.strings(o.build, "$.build");
  if (build.length === 0) {
    r.fail("$.build", "needs at least one command");
  }
  const buildMinutes =
    o.build_minutes === undefined
      ? 10
      : (r.number(o.build_minutes, "$.build_minutes", 1, 30, true) ?? 10);
  let start: string | null = null;
  if (o.start !== undefined) {
    const s = r.object(o.start, "$.start", ["command"], ["command"]);
    start =
      (s === undefined ? undefined : r.string(s.command, "$.start.command")) ??
      null;
  }
  const clientPaths = r.strings(o.client_paths, "$.client_paths");

  const promptFile = join(dir, "prompt.md");
  let prompt = "";
  if (!existsSync(promptFile)) {
    r.fail("prompt.md", "is missing");
  } else {
    prompt = readFileSync(promptFile, "utf8");
    if (skill !== null && !prompt.includes(`\`${skill}\``)) {
      r.fail("prompt.md", `must name the skill as \`${skill}\``);
    }
    if (o.gate !== undefined) {
      // The agent must find the skills itself (spec 0086, AC-2).
      for (const named of skills.filter((s) =>
        new RegExp(
          `(^|[^a-z0-9-])${s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}([^a-z0-9-]|$)`,
        ).test(prompt),
      )) {
        r.fail("prompt.md", `must not name the skill ${named}`);
      }
    }
  }
  if (!existsSync(join(dir, "check.ts"))) {
    r.fail("check.ts", "is missing");
  }
  if (!existsSync(join(dir, "solution"))) {
    r.fail("solution/", "is missing (the golden self test needs it, AC-12)");
  }

  if (r.problems.length > 0) {
    throw new ScenarioError(r.problems.join("\n"));
  }
  return {
    name,
    dir,
    skill,
    seed,
    setup,
    agentAdmin,
    agentLogin,
    env,
    envFile,
    caps,
    attempts,
    gate,
    build,
    buildMinutes,
    start,
    clientPaths,
    prompt,
  };
}

/** Every scenario folder under scenarios/, in name order. */
export function scenarioNames(scenariosDir: string): string[] {
  return readdirSync(scenariosDir)
    .filter(
      (n) =>
        statSync(join(scenariosDir, n)).isDirectory() && !n.startsWith("_"),
    )
    .sort();
}

/** The skill folders of skills/ (those holding a SKILL.md), in name order. */
export function skillNames(skillsDir: string): string[] {
  return readdirSync(skillsDir)
    .filter((n) => existsSync(join(skillsDir, n, "SKILL.md")))
    .sort();
}

/** AC-1: each skill has exactly one scenario, and each scenario's skill exists. Answers every problem. */
export function coverageProblems(
  scenarios: readonly Scenario[],
  skills: readonly string[],
): string[] {
  const problems: string[] = [];
  for (const skill of skills) {
    const covering = scenarios
      .filter((s) => s.skill === skill)
      .map((s) => s.name);
    if (covering.length === 0) {
      problems.push(`skill ${skill} has no scenario`);
    } else if (covering.length > 1) {
      problems.push(
        `skill ${skill} has ${covering.length} scenarios: ${covering.join(", ")}`,
      );
    }
  }
  for (const s of scenarios) {
    if (s.skill !== null && !skills.includes(s.skill)) {
      problems.push(
        `scenario ${s.name} names ${s.skill}, which is not in skills/`,
      );
    }
  }
  return problems;
}
