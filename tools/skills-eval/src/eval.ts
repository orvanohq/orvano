// The skills eval (spec 0081): `node tools/skills-eval/src/eval.ts run`. For each scenario, a fresh project, a work
// folder with the installed skills, the pinned Claude Code (or no agent, or the golden solution), the build, the check
// and a redacted report. Exit 0 all passed, 1 any failed or errored, 2 usage or scenario error, 3 no key in CI.

import { execFileSync } from "node:child_process";
import {
  existsSync,
  mkdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { homedir, tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { pathToFileURL } from "node:url";

import {
  claudeSignedIn,
  claudeVersion,
  readPin,
  redactJson,
  runAgent,
  skillUse,
  type AgentOutcome,
} from "./agent.ts";
import {
  CheckFailed,
  makeCheck,
  secretsInClient,
  type CheckFunction,
  type Step,
} from "./checks.ts";
import { agentEnv, withoutApiKey } from "./env.ts";
import { run, sh, tail } from "./exec.ts";
import {
  ApprovalWatcher,
  contractScopes,
  deleteProject,
  provision,
  readServerFile,
  type ContractScopes,
  type Provisioned,
  type ServerFile,
} from "./provision.ts";
import { Redactor } from "./redact.ts";
import {
  type AttemptResult,
  bareSeedProblems,
  leakScan,
  noKeyNotice,
  type Reason,
  type RunResult,
  type ScenarioResult,
  scenarioStatus,
  summaryMarkdown,
  transcriptMarkdown,
  writeRedacted,
} from "./report.ts";
import {
  coverageProblems,
  readScenario,
  ScenarioError,
  scenarioNames,
  skillNames,
  type Scenario,
} from "./scenario.ts";
import {
  makeAttemptDirs,
  prepareWork,
  resolveEnvFile,
  type SdkPaths,
} from "./workdir.ts";

const toolRoot = resolve(dirname(new URL(import.meta.url).pathname), "..");
const repoRoot = resolve(toolRoot, "..", "..");

export type AgentKind = "claude" | "none" | "golden";

export interface Options {
  readonly only: readonly string[] | null;
  readonly out: string;
  readonly server: string;
  readonly claude: string;
  readonly cli: string;
  readonly agent: AgentKind;
  readonly runBudget: number;
  readonly maxMinutes: number;
  readonly tsSdk: string | null;
  readonly keepWork: boolean;
}

export class UsageError extends Error {}

const usage = `Usage: node tools/skills-eval/src/eval.ts run --cli <path> [--server <file>] [--claude <path>]
       [--only a,b] [--out <dir>] [--agent claude|none|golden] [--run-budget <usd>] [--max-minutes <n>]
       [--ts-sdk <tarball>] [--keep-work]`;

export function parseOptions(
  args: readonly string[],
  env: Readonly<Record<string, string | undefined>>,
  now: Date,
): Options {
  if (args[0] !== "run") {
    throw new UsageError(usage);
  }
  const values = new Map<string, string>();
  const flags = new Set<string>();
  for (let i = 1; i < args.length; i++) {
    const arg = args[i] ?? "";
    if (arg === "--keep-work") {
      flags.add(arg);
      continue;
    }
    if (
      ![
        "--only",
        "--out",
        "--server",
        "--claude",
        "--cli",
        "--agent",
        "--run-budget",
        "--max-minutes",
        "--ts-sdk",
      ].includes(arg)
    ) {
      throw new UsageError(`Unknown option ${arg}.\n${usage}`);
    }
    const value = args[i + 1];
    if (value === undefined || value.startsWith("--")) {
      throw new UsageError(`${arg} needs a value.\n${usage}`);
    }
    values.set(arg, value);
    i++;
  }
  const agent = values.get("--agent") ?? "claude";
  if (agent !== "claude" && agent !== "none" && agent !== "golden") {
    throw new UsageError(`--agent must be claude, none or golden.`);
  }
  const cli = values.get("--cli");
  if (cli === undefined) {
    throw new UsageError(
      `--cli is required: the orvano CLI built from this checkout.\n${usage}`,
    );
  }
  const number = (
    flag: string,
    fallback: number,
    min: number,
    max: number,
  ): number => {
    const raw = values.get(flag);
    if (raw === undefined) {
      return fallback;
    }
    const n = Number(raw);
    if (!Number.isFinite(n) || n < min || n > max) {
      throw new UsageError(`${flag} must be a number from ${min} to ${max}.`);
    }
    return n;
  };
  const stamp = now.toISOString().replace(/[-:]/g, "").replace(/\..*$/, "Z");
  const only = values.get("--only");
  return {
    only:
      only === undefined
        ? null
        : only
            .split(",")
            .map((s) => s.trim())
            .filter((s) => s !== ""),
    out: resolve(values.get("--out") ?? join(repoRoot, `skills-eval-${stamp}`)),
    server: resolve(
      values.get("--server") ?? join(repoRoot, ".sdk-test-server.json"),
    ),
    claude: values.get("--claude") ?? "claude",
    cli: resolve(cli),
    agent,
    runBudget: number("--run-budget", 12, 0, 1000),
    maxMinutes: number("--max-minutes", 600, 1, 10_000),
    tsSdk: values.has("--ts-sdk")
      ? resolve(values.get("--ts-sdk") ?? "")
      : null,
    keepWork: flags.has("--keep-work") || env.CI !== "true",
  };
}

/** The scenarios to run: every one with a skill, or exactly those --only names (AC-1, AC-2). */
export function selectScenarios(
  all: readonly Scenario[],
  only: readonly string[] | null,
): Scenario[] {
  if (only === null) {
    return all.filter((s) => s.skill !== null);
  }
  const unknown = only.filter((name) => !all.some((s) => s.name === name));
  if (unknown.length > 0) {
    throw new UsageError(
      `--only names unknown scenarios: ${unknown.join(", ")}`,
    );
  }
  return all.filter((s) => only.includes(s.name));
}

function attemptOf(
  n: number,
  status: AttemptResult["status"],
  reason: Reason | null,
  note: string | null,
  extra: Partial<AttemptResult> = {},
): AttemptResult {
  return {
    n,
    status,
    reason,
    cap: null,
    turns: 0,
    cost_usd: 0,
    cost_known: true,
    duration_s: 0,
    approvals: [],
    steps: [],
    note,
    ...extra,
  };
}

interface Shared {
  readonly options: Options;
  readonly mode: "ci" | "local";
  readonly apiKey: string | null;
  readonly model: string;
  readonly server: ServerFile;
  readonly scopes: ContractScopes;
  readonly sdk: SdkPaths;
  readonly redactor: Redactor;
  readonly workBase: string;
  readonly caches: Record<string, string>;
}

async function loadCheck(scenario: Scenario): Promise<CheckFunction> {
  const module = (await import(
    pathToFileURL(join(scenario.dir, "check.ts")).href
  )) as { default?: unknown };
  if (typeof module.default !== "function") {
    throw new Error(
      `scenarios/${scenario.name}/check.ts has no default export function`,
    );
  }
  return module.default as CheckFunction;
}

async function runAttempt(
  shared: Shared,
  scenario: Scenario,
  n: number,
): Promise<AttemptResult> {
  const { options, redactor } = shared;
  const started = Date.now();
  const files = join(options.out, scenario.name, `attempt-${n}`);
  mkdirSync(files, { recursive: true });
  let setupLog = "";

  let provisioned: Provisioned;
  try {
    provisioned = await provision(
      shared.server,
      scenario,
      n,
      shared.scopes,
      redactor,
    );
  } catch (error) {
    writeRedacted(
      join(files, "setup.log"),
      String((error as Error).stack ?? error),
      redactor,
    );
    return attemptOf(
      n,
      "error",
      "setup_failed",
      redactor.redact(
        `project setup failed: ${(error as Error).message}`.slice(0, 500),
      ),
    );
  }
  console.log(`  project ${provisioned.projectName}`);
  const dirs = makeAttemptDirs(
    shared.workBase,
    scenario.name,
    n,
    provisioned.evalId,
  );
  const envFile = resolveEnvFile(scenario, provisioned, shared.server.url);
  const isolatedHome = shared.mode === "ci" || shared.apiKey !== null;
  const env = agentEnv({
    base: { ...process.env, ...shared.caches },
    binDir: dirs.bin,
    home: isolatedHome ? dirs.home : homedir(),
    localSignIn: !isolatedHome,
    tmp: dirs.tmp,
    url: shared.server.url,
    project: provisioned.project,
    token: scenario.agentLogin ? null : provisioned.agentToken,
    configDir: dirs.config,
    evalId: provisioned.evalId,
    apiKey: options.agent === "claude" ? shared.apiKey : null,
    extra: { ...scenario.env, ...envFile },
  });
  const quietEnv = withoutApiKey(env);
  // The app under test never gets the agent's token: a build or a running app that used it would prove nothing.
  const appEnv = { ...quietEnv };
  delete appEnv.ORVANO_TOKEN;
  // Nor the attempt's CLI login: an empty config folder of its own.
  appEnv.ORVANO_CONFIG_DIR = join(dirs.root, "app-config");

  // Approvals are answered from the start, so a golden solution's apply.sh waits on one as an agent would.
  const watcher = new ApprovalWatcher(provisioned.manage);
  watcher.start();
  try {
    if (scenario.agentLogin) {
      // Sites take a member's CLI login (spec 0076), so the CLI is signed in as a person's would be, inside the
      // attempt's own config folder. The token goes in on standard input, never on a command line.
      const token = shared.server.cliTokenSite;
      if (token === null) {
        throw new Error(
          "the server file has no cli_token_site; start tools/Orvano.SdkTestServer from this checkout",
        );
      }
      const login = await run(
        options.cli,
        ["login", "--token", "-", "--url", shared.server.url, "--no-input"],
        { cwd: dirs.work, env: quietEnv, input: token, timeoutMs: 60_000 },
      );
      setupLog += `orvano login --token - (exit ${login.code})\n`;
      if (login.code !== 0) {
        throw new Error(`orvano login exited ${login.code}: ${login.out}`);
      }
    }
    setupLog += await prepareWork({
      scenario,
      dirs,
      provisioned,
      url: shared.server.url,
      cli: options.cli,
      sdk: shared.sdk,
      golden: options.agent === "golden",
      env: quietEnv,
      envFile,
    });
  } catch (error) {
    await watcher.stop();
    writeRedacted(
      join(files, "setup.log"),
      `${setupLog}\n${String((error as Error).stack ?? error)}`,
      redactor,
    );
    await deleteProject(provisioned.manage, provisioned.project);
    return attemptOf(
      n,
      "error",
      "setup_failed",
      redactor.redact(
        `work folder setup failed: ${(error as Error).message}`.slice(0, 500),
      ),
    );
  }

  let outcome: AgentOutcome | null = null;
  try {
    if (options.agent === "claude") {
      console.log(
        `  agent running (caps: ${scenario.caps.turns} turns, ${scenario.caps.minutes} min, ${scenario.caps.usd} USD)`,
      );
      const stream: string[] = [];
      outcome = await runAgent({
        claude: options.claude,
        model: shared.model,
        caps: scenario.caps,
        cwd: dirs.work,
        env,
        prompt: scenario.prompt,
        redactor,
        onEvent: (event) => {
          stream.push(JSON.stringify(event));
        },
      });
      writeRedacted(
        join(files, "transcript.md"),
        transcriptMarkdown(outcome.events),
        redactor,
      );
      if (shared.mode === "local") {
        // Each event was redacted string by string as it arrived; a second pass over the JSON text could let a
        // pattern swallow an escape and break the line, so it is redacted again the same way (the leak scan still
        // covers the file).
        writeFileSync(
          join(files, "transcript.jsonl"),
          `${stream
            .map((line) =>
              JSON.stringify(redactJson(JSON.parse(line) as unknown, redactor)),
            )
            .join("\n")}\n`,
        );
      }
    }
  } catch (error) {
    await watcher.stop();
    writeRedacted(
      join(files, "setup.log"),
      `${setupLog}\n${String((error as Error).stack ?? error)}`,
      redactor,
    );
    await deleteProject(provisioned.manage, provisioned.project);
    return attemptOf(
      n,
      "error",
      "agent_start_failed",
      redactor.redact(
        `the agent did not start: ${(error as Error).message}`.slice(0, 500),
      ),
    );
  }
  const approvals = await watcher.stop();
  const agentFacts: Partial<AttemptResult> = {
    cap: outcome?.cap ?? null,
    turns: outcome?.turns ?? 0,
    cost_usd: outcome?.costUsd ?? 0,
    cost_known: outcome?.costKnown ?? true,
    approvals,
  };

  if (outcome?.apiError != null) {
    writeRedacted(
      join(files, "setup.log"),
      `${setupLog}\nagent stderr:\n${outcome.stderrTail}`,
      redactor,
    );
    await deleteProject(provisioned.manage, provisioned.project);
    return attemptOf(
      n,
      "error",
      "api_error",
      redactor.redact(
        `the agent's API refused before its first turn: ${outcome.apiError}`,
      ),
      {
        ...agentFacts,
        duration_s: Math.round((Date.now() - started) / 1000),
      },
    );
  }

  const steps: Step[] = [];
  if (scenario.skill !== null) {
    if (options.agent === "golden") {
      steps.push({
        name: "skill_used",
        status: "passed",
        detail: "golden solution (no agent)",
      });
    } else {
      const used =
        outcome === null ? null : skillUse(outcome.events, scenario.skill);
      steps.push(
        used === null
          ? {
              name: "skill_used",
              status: "failed",
              detail: `the transcript never loads ${scenario.skill}`,
            }
          : { name: "skill_used", status: "passed", detail: used },
      );
    }
  }

  let buildLog = "";
  let buildOk = true;
  for (const command of scenario.build) {
    const ran = await sh(command, {
      cwd: dirs.work,
      env: appEnv,
      timeoutMs: scenario.buildMinutes * 60_000,
    });
    buildLog += `$ ${command} (exit ${ran.code}${ran.timedOut ? ", timed out" : ""})\n${ran.out}\n`;
    if (ran.code !== 0) {
      steps.push({
        name: "build",
        status: "failed",
        detail: `\`${command}\` exited ${ran.code}${ran.timedOut ? " (timed out)" : ""}:\n${tail(ran.out, 60)}`,
      });
      buildOk = false;
      break;
    }
  }
  if (buildOk) {
    steps.push({
      name: "build",
      status: "passed",
      detail: scenario.build.map((c) => `\`${c}\``).join(", "),
    });
  }
  writeRedacted(join(files, "build.log"), buildLog, redactor);

  if (buildOk) {
    const check = makeCheck({
      dir: dirs.work,
      project: provisioned.project,
      url: shared.server.url,
      evalId: provisioned.evalId,
      manage: provisioned.manage,
      serverKey: provisioned.serverKey,
      users: provisioned.users,
      mailpit: shared.server.mailpitUrl,
      start: scenario.start,
      env: appEnv,
    });
    try {
      const fn = await loadCheck(scenario);
      await fn(check.context);
      if (!check.steps.some((s) => s.status === "failed")) {
        const leaks = secretsInClient(dirs.work, scenario.clientPaths);
        check.context.expect(
          "no_secret_in_client",
          leaks.length === 0,
          leaks.length === 0
            ? `none in ${scenario.clientPaths.join(", ")}`
            : leaks.join("; "),
        );
      }
    } catch (error) {
      if (!(error instanceof CheckFailed)) {
        check.steps.push({
          name: "check",
          status: "failed",
          detail: `the check threw: ${(error as Error).message}`.slice(0, 1000),
        });
        check.context.log(String((error as Error).stack ?? error));
      }
    } finally {
      await check.close();
    }
    steps.push(
      ...check.steps.map((s) => ({ ...s, detail: redactor.redact(s.detail) })),
    );
    writeRedacted(join(files, "check.log"), check.logText(), redactor);
  }

  const deleted = await deleteProject(provisioned.manage, provisioned.project);
  if (deleted !== null) {
    setupLog += `${deleted}\n`;
  }
  writeRedacted(join(files, "setup.log"), setupLog, redactor);
  if (!options.keepWork) {
    rmSync(dirs.root, { recursive: true, force: true });
  } else {
    console.log(`  work folder kept: ${dirs.work}`);
  }

  const failed = steps.find((s) => s.status === "failed");
  let reason: Reason | null = null;
  if (agentFacts.cap !== null) {
    reason = "cap";
  } else if (failed?.name === "skill_used") {
    reason = "skill_not_used";
  } else if (failed?.name === "build") {
    reason = "build_failed";
  } else if (failed !== undefined) {
    reason = "check_failed";
  }
  const status = reason === null ? "passed" : "failed";
  const result = attemptOf(n, status, reason, null, {
    ...agentFacts,
    steps,
    duration_s: Math.round((Date.now() - started) / 1000),
  });
  writeRedacted(
    join(files, "result.json"),
    `${JSON.stringify(result, null, 2)}\n`,
    redactor,
  );
  return result;
}

function gitCommit(): string {
  try {
    return execFileSync("git", ["rev-parse", "HEAD"], {
      cwd: repoRoot,
      encoding: "utf8",
    }).trim();
  } catch {
    return "unknown";
  }
}

async function packSdk(
  out: string,
  env: Readonly<Record<string, string>>,
): Promise<string> {
  const dest = join(out, ".sdk");
  mkdirSync(dest, { recursive: true });
  const sdkDir = join(repoRoot, "sdks", "ts", "orvano");
  if (!existsSync(join(sdkDir, "dist"))) {
    throw new UsageError(
      "sdks/ts/orvano has no dist/: run `pnpm --filter orvano build` first, or pass --ts-sdk.",
    );
  }
  const ran = await run("pnpm", ["pack", "--pack-destination", dest], {
    cwd: sdkDir,
    env,
    timeoutMs: 5 * 60_000,
  });
  const tarball = /(\S+\.tgz)\s*$/.exec(ran.out.trim())?.[1];
  if (ran.code !== 0 || tarball === undefined) {
    throw new UsageError(`pnpm pack of sdks/ts/orvano failed:\n${ran.out}`);
  }
  return tarball.startsWith("/") ? tarball : join(dest, tarball);
}

function loadScenarios(only: readonly string[] | null): Scenario[] {
  const scenariosDir = join(toolRoot, "scenarios");
  const seedsDir = join(toolRoot, "seeds");
  const problems: string[] = [];
  const all: Scenario[] = [];
  for (const name of scenarioNames(scenariosDir)) {
    try {
      all.push(readScenario(join(scenariosDir, name), name, seedsDir));
    } catch (error) {
      if (!(error instanceof ScenarioError)) {
        throw error;
      }
      problems.push(error.message);
    }
  }
  const coverage = coverageProblems(all, skillNames(join(repoRoot, "skills")));
  if (only === null) {
    problems.push(...coverage);
  } else if (coverage.length > 0) {
    console.warn(
      `Scenario coverage (not enforced with --only):\n  ${coverage.join("\n  ")}`,
    );
  }
  if (problems.length > 0) {
    throw new UsageError(`Scenario problems:\n${problems.join("\n")}`);
  }
  return selectScenarios(all, only);
}

export async function main(args: readonly string[]): Promise<number> {
  const startedAt = new Date();
  let options: Options;
  let scenarios: Scenario[];
  try {
    options = parseOptions(args, process.env, startedAt);
    scenarios = loadScenarios(options.only);
  } catch (error) {
    console.error((error as Error).message);
    return 2;
  }
  const mode = process.env.CI === "true" ? "ci" : "local";
  const apiKey =
    (process.env.ANTHROPIC_API_KEY ?? "") === ""
      ? null
      : (process.env.ANTHROPIC_API_KEY ?? null);
  const pin = readPin(toolRoot);
  const redactor = new Redactor();
  if (apiKey !== null) {
    redactor.register(apiKey);
  }
  const run: RunResult = {
    format: 1,
    commit: gitCommit(),
    mode,
    partial: options.only !== null || options.agent !== "claude",
    agent: {
      name: "claude-code",
      version: pin.claudeCode,
      model: pin.model,
      kind: options.agent,
    },
    started_at: startedAt.toISOString(),
    finished_at: startedAt.toISOString(),
    cost_usd: 0,
    run_budget_usd: options.runBudget,
    error: null,
    scenarios: scenarios.map((s): ScenarioResult => ({
      name: s.name,
      skill: s.skill,
      status: "error",
      attempts: [],
    })),
  };
  mkdirSync(options.out, { recursive: true });
  const finish = (): number => {
    run.finished_at = new Date().toISOString();
    for (const s of run.scenarios) {
      s.status = scenarioStatus(s.attempts);
    }
    writeRedacted(
      join(options.out, "results.json"),
      `${JSON.stringify(run, null, 2)}\n`,
      redactor,
    );
    writeRedacted(
      join(options.out, "summary.md"),
      summaryMarkdown(run),
      redactor,
    );
    const hits = leakScan(options.out, redactor.values(), (rel) =>
      rel.startsWith(".sdk/"),
    );
    if (hits.length > 0) {
      run.error = "leak_scan";
      writeFileSync(
        join(options.out, "results.json"),
        `${JSON.stringify(run, null, 2)}\n`,
      );
      writeRedacted(
        join(options.out, "summary.md"),
        `${summaryMarkdown(run)}\nThe leak scan deleted: ${hits.join(", ")}\n`,
        redactor,
      );
      console.error(
        `The leak scan found a registered value and deleted: ${hits.join(", ")}`,
      );
      return 1;
    }
    console.log(`\n${readFileSync(join(options.out, "summary.md"), "utf8")}`);
    console.log(`Results: ${options.out}`);
    if (options.agent === "none") {
      const problems = bareSeedProblems(run.scenarios);
      console.log(
        problems.length === 0
          ? "Self test (no agent): every scenario failed its own check or build, as it must."
          : `Self test (no agent) FAILED: these did not fail a step of their own on the bare seed: ${problems.join(", ")}`,
      );
      return problems.length === 0 ? 0 : 1;
    }
    return run.scenarios.every((s) => s.status === "passed") ? 0 : 1;
  };

  if (options.agent === "claude" && mode === "ci" && apiKey === null) {
    for (const s of run.scenarios) {
      s.attempts.push(attemptOf(1, "skipped", "no_api_key", noKeyNotice));
    }
    console.log(`::notice title=Skills eval skipped::${noKeyNotice}`);
    finish();
    return 3;
  }

  const realEnv: Record<string, string> = {};
  for (const [name, value] of Object.entries(process.env)) {
    if (value !== undefined && name !== "ANTHROPIC_API_KEY") {
      realEnv[name] = value;
    }
  }
  if (options.agent === "claude") {
    const version = await claudeVersion(options.claude, realEnv, repoRoot);
    if (version !== pin.claudeCode) {
      console.error(
        `Claude Code at ${options.claude} is ${version ?? "not runnable"}; the pin is ${pin.claudeCode} (tools/skills-eval/agent.json).`,
      );
      return 2;
    }
    if (mode === "local") {
      console.warn(
        "Warning: the agent runs with bypassPermissions and may run any command in its work folder.",
      );
      if (apiKey === null) {
        console.warn(
          "Warning: no ANTHROPIC_API_KEY, so Claude Code uses your own sign in and your real HOME: your user settings and skills may reach the agent. A local run never counts for a release.",
        );
        // Asked with the agent's own HOME, USER and PATH, so a sign in the agent cannot reach stops the run here.
        const probe: Record<string, string> = {
          PATH: realEnv.PATH ?? "/usr/bin:/bin",
          HOME: homedir(),
          TERM: "dumb",
        };
        if (realEnv.USER !== undefined) {
          probe.USER = realEnv.USER;
        }
        if (!(await claudeSignedIn(options.claude, probe, repoRoot))) {
          console.error(
            `Claude Code at ${options.claude} is not signed in. Run it once with \`auth login\`, or set ANTHROPIC_API_KEY.`,
          );
          return 2;
        }
      }
    }
  }

  let shared: Shared;
  try {
    const server = readServerFile(options.server);
    for (const secret of server.secrets) {
      redactor.register(secret);
    }
    const caches: Record<string, string> = {};
    if (process.env.npm_config_store_dir === undefined) {
      const store = await run_("pnpm", ["store", "path"], realEnv);
      if (store !== null) {
        caches.npm_config_store_dir = store;
      }
    }
    if (process.env.PUB_CACHE === undefined) {
      caches.PUB_CACHE = join(homedir(), ".pub-cache");
    }
    shared = {
      options,
      mode,
      apiKey,
      model: pin.model,
      server,
      scopes: contractScopes(repoRoot),
      sdk: {
        tsTarball: options.tsSdk ?? (await packSdk(options.out, realEnv)),
        dartOrvano: join(repoRoot, "sdks", "dart", "orvano"),
        dartFlutter: join(repoRoot, "sdks", "dart", "orvano_flutter"),
      },
      redactor,
      workBase: join(
        process.env.RUNNER_TEMP ?? tmpdir(),
        `skills-eval-work-${startedAt.getTime()}`,
      ),
      caches,
    };
  } catch (error) {
    console.error((error as Error).message);
    return 2;
  }

  // A self test is deterministic: one attempt each (AC-12).
  const attemptsOf = (scenario: Scenario): number =>
    options.agent === "claude" ? scenario.attempts : 1;
  const maxAttempts = Math.max(...scenarios.map(attemptsOf));
  const deadline = startedAt.getTime() + options.maxMinutes * 60_000;
  let stopped: Reason | null = null;
  for (let round = 1; round <= maxAttempts; round++) {
    for (const [i, scenario] of scenarios.entries()) {
      const result = run.scenarios[i];
      if (
        result === undefined ||
        round > attemptsOf(scenario) ||
        (result.attempts.length > 0 &&
          scenarioStatus(result.attempts) === "passed")
      ) {
        continue;
      }
      if (
        stopped === null &&
        options.agent === "claude" &&
        run.cost_usd + scenario.caps.usd > options.runBudget
      ) {
        stopped = "run_budget";
      }
      if (
        stopped === null &&
        Date.now() + scenario.caps.minutes * 60_000 > deadline
      ) {
        stopped = "run_time";
      }
      if (stopped !== null) {
        result.attempts.push(
          attemptOf(
            round,
            "error",
            stopped,
            stopped === "run_budget"
              ? "the run budget would be passed"
              : "the run's time limit would be passed",
          ),
        );
        continue;
      }
      console.log(`${scenario.name}: attempt ${round}`);
      let attempt = await runAttempt(shared, scenario, round);
      run.cost_usd += attempt.cost_usd;
      if (attempt.reason === "api_error") {
        // AC-13: one more try after 30 seconds, not counted against attempts.
        result.attempts.push(attempt);
        console.log(`  api_error, retrying once in 30 seconds`);
        await new Promise((r) => setTimeout(r, 30_000));
        attempt = await runAttempt(shared, scenario, round);
        run.cost_usd += attempt.cost_usd;
      }
      result.attempts.push(attempt);
      console.log(
        `  ${attempt.status}${attempt.reason === null ? "" : ` (${attempt.reason})`}`,
      );
    }
  }
  if (!options.keepWork) {
    rmSync(shared.workBase, { recursive: true, force: true });
  }
  return finish();
}

async function run_(
  program: string,
  args: readonly string[],
  env: Readonly<Record<string, string>>,
): Promise<string | null> {
  try {
    const ran = await run(program, args, {
      cwd: repoRoot,
      env,
      timeoutMs: 60_000,
    });
    return ran.code === 0 ? (ran.out.trim().split("\n").pop() ?? null) : null;
  } catch {
    return null;
  }
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? "").href) {
  process.exitCode = await main(process.argv.slice(2));
}
