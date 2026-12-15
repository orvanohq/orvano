// The skills eval (spec 0081): `node tools/skills-eval/src/eval.ts run`. For each scenario, a fresh project, a work
// folder with the installed skills, the pinned Claude Code (or no agent, or the golden solution), the build, the check
// and a redacted report. Exit 0 all passed, 1 any failed or errored, 2 usage or scenario error, 3 no key in CI.

import { execFileSync } from "node:child_process";
import {
  existsSync,
  mkdirSync,
  readFileSync,
  realpathSync,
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
import { copySource } from "./evidence.ts";
import { run, sh, sweepProcesses, tail, waitPortFree } from "./exec.ts";
import {
  gatePassed,
  holdReason,
  inputsStep,
  gateStatus,
  guardedEnvNames,
  guardPath,
  inputsUsed,
  isolationBreach,
  reservedForGates,
  runsStarted,
} from "./gate.ts";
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
  /** `--no-skills` (spec 0086, AC-11): a baseline run with no skill installed; never counts at the gate. */
  readonly noSkills: boolean;
}

export class UsageError extends Error {}

const usage = `Usage: node tools/skills-eval/src/eval.ts run --cli <path> [--server <file>] [--claude <path>]
       [--only a,b] [--out <dir>] [--agent claude|none|golden] [--run-budget <usd>] [--max-minutes <n>]
       [--ts-sdk <tarball>] [--keep-work] [--no-skills]`;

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
    if (arg === "--keep-work" || arg === "--no-skills") {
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
    runBudget: number("--run-budget", 20, 0, 1000),
    maxMinutes: number("--max-minutes", 600, 1, 10_000),
    tsSdk: values.has("--ts-sdk")
      ? resolve(values.get("--ts-sdk") ?? "")
      : null,
    keepWork: flags.has("--keep-work") || env.CI !== "true",
    noSkills: flags.has("--no-skills"),
  };
}

/** The scenarios to run: every one with a skill and every gate scenario, or exactly those --only names (AC-1, AC-2;
 * spec 0086, AC-6). */
export function selectScenarios(
  all: readonly Scenario[],
  only: readonly string[] | null,
): Scenario[] {
  if (only === null) {
    return all.filter((s) => s.skill !== null || s.gate !== null);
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
    skills_used: [],
    mcp_tools: {},
    app_digest: null,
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
  /** The skill folders of skills/. */
  readonly skills: readonly string[];
  /** The checkout, the main checkout and the output folder, as given and real (spec 0086, AC-8). */
  readonly guardRoots: readonly string[];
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
  const isolate = scenario.gate !== null;
  if (isolate) {
    env.PATH = guardPath(env.PATH ?? "", shared.guardRoots);
  }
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
    if (isolate) {
      const named = guardedEnvNames(env, shared.guardRoots);
      if (named.length > 0) {
        throw new Error(
          `the agent's environment still names the checkout or the output folder: ${named.join(", ")}`,
        );
      }
    }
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
      isolate,
      noSkills: options.noSkills,
      env: quietEnv,
      envFile,
    });
  } catch (error) {
    // AC-7b: a failed start may still have left processes behind.
    sweepProcesses(dirs.root);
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
    // AC-7b: a failed start may still have left processes behind.
    sweepProcesses(dirs.root);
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
  if (outcome !== null) {
    // AC-7b (spec 0086): nothing the agent started survives it, so the port and the folder are the check's.
    const swept = sweepProcesses(dirs.root);
    const free = await waitPortFree(3000, 10_000);
    setupLog += `after the agent: ${swept} leftover processes killed; port 3000 ${free ? "free" : "still busy"}\n`;
    if (!free) {
      // Held by a process outside the attempt: not the agent's failure, so not charged to it.
      await watcher.stop();
      writeRedacted(join(files, "setup.log"), setupLog, redactor);
      await deleteProject(provisioned.manage, provisioned.project);
      return attemptOf(
        n,
        "error",
        "setup_failed",
        "port 3000 is still in use after the agent ended and its leftover processes were stopped",
        {
          turns: outcome.turns,
          cost_usd: outcome.costUsd,
          cost_known: outcome.costKnown,
        },
      );
    }
  }
  const approvals = await watcher.stop();
  const used =
    outcome === null ? null : inputsUsed(outcome.events, shared.skills);
  const agentFacts: Partial<AttemptResult> = {
    skills_used: used?.skillsUsed ?? [],
    mcp_tools: used?.mcpTools ?? {},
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
    if (options.noSkills) {
      steps.push({
        name: "skill_used",
        status: "skipped",
        detail: "baseline: no skills installed",
      });
    } else if (options.agent === "golden") {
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

  let breach: string | null = null;
  let appDigest: string | null = null;
  if (scenario.gate !== null) {
    // AC-8 and AC-9 (spec 0086), before the build; the build and check still run, for diagnosis.
    if (outcome === null) {
      steps.push(
        { name: "isolation", status: "passed", detail: "no agent" },
        { name: "inputs_used", status: "passed", detail: "no agent" },
      );
    } else {
      breach = isolationBreach(outcome.events, {
        roots: shared.guardRoots,
        serverHost: new URL(shared.server.url).hostname,
        skills: shared.skills,
        works: realWorks(dirs.work),
        home: isolatedHome ? dirs.home : homedir(),
        localSignIn: !isolatedHome,
      });
      steps.push(
        breach === null
          ? {
              name: "isolation",
              status: "passed",
              detail:
                "no guarded folder, web tool or outside host in the transcript",
            }
          : { name: "isolation", status: "failed", detail: breach },
      );
      steps.push(inputsStep(used, options.noSkills));
    }
    // AC-10: the app as the agent left it, before the build touches it.
    try {
      appDigest = copySource(dirs.work, join(files, "source"), redactor).digest;
    } catch (error) {
      setupLog += `source copy failed: ${(error as Error).message}\n`;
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
      redactor,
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
  if (breach !== null) {
    reason = "isolation_breach";
  } else if (agentFacts.cap !== null) {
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
    app_digest: appDigest,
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

/** The folders the agent must never name (spec 0086, AC-8), as given and as real paths. */
function guardRoots(out: string): string[] {
  const roots = [repoRoot, out];
  try {
    const common = execFileSync("git", ["rev-parse", "--git-common-dir"], {
      cwd: repoRoot,
      encoding: "utf8",
    }).trim();
    roots.push(dirname(resolve(repoRoot, common)));
  } catch {
    // not a git checkout: the checkout itself is guarded
  }
  const all = new Set<string>();
  for (const root of roots) {
    all.add(root);
    try {
      all.add(realpathSync(root));
    } catch {
      // not made yet
    }
  }
  return [...all];
}

function loadScenarios(only: readonly string[] | null): Scenario[] {
  const scenariosDir = join(toolRoot, "scenarios");
  const seedsDir = join(toolRoot, "seeds");
  const problems: string[] = [];
  const all: Scenario[] = [];
  for (const name of scenarioNames(scenariosDir)) {
    try {
      all.push(
        readScenario(
          join(scenariosDir, name),
          name,
          seedsDir,
          skillNames(join(repoRoot, "skills")),
        ),
      );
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
    partial:
      options.only !== null || options.agent !== "claude" || options.noSkills,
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
    ...(options.noSkills ? { baseline: true as const } : {}),
    scenarios: scenarios.map((s): ScenarioResult => ({
      name: s.name,
      skill: s.skill,
      status: "error",
      attempts: [],
      ...(s.gate === null
        ? {}
        : {
            // A self test runs a gate scenario once, needing that one run.
            gate:
              options.agent === "claude"
                ? {
                    runs: s.gate.runs,
                    passes_required: s.gate.passes,
                    passed: 0,
                  }
                : { runs: 1, passes_required: 1, passed: 0 },
          }),
    })),
  };
  mkdirSync(options.out, { recursive: true });
  const finish = (): number => {
    run.finished_at = new Date().toISOString();
    for (const s of run.scenarios) {
      if (s.gate !== undefined) {
        s.gate.passed = gatePassed(s.attempts);
        s.status = gateStatus(s.attempts, {
          runs: s.gate.runs,
          passes: s.gate.passes_required,
        });
      } else {
        s.status = scenarioStatus(s.attempts);
      }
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
      skills: skillNames(join(repoRoot, "skills")),
      guardRoots: guardRoots(options.out),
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

  // A self test is deterministic: one attempt each (AC-12). A gate scenario runs gate.runs times (spec 0086, AC-7).
  const attemptsOf = (scenario: Scenario): number =>
    options.agent !== "claude" ? 1 : (scenario.gate?.runs ?? scenario.attempts);
  // AC-7a (spec 0086): what the gate runs not yet started still need.
  const gateReserve = (): { usd: number; minutes: number } =>
    reservedForGates(
      scenarios.flatMap((s, i) =>
        s.gate === null || options.agent !== "claude"
          ? []
          : [
              {
                runs: s.gate.runs,
                started: runsStarted(run.scenarios[i]?.attempts ?? []),
                usd: s.caps.usd,
                minutes: s.caps.minutes,
              },
            ],
      ),
    );
  const maxAttempts = Math.max(...scenarios.map(attemptsOf));
  const deadline = startedAt.getTime() + options.maxMinutes * 60_000;
  let stopped: Reason | null = null;
  for (let round = 1; round <= maxAttempts; round++) {
    for (const [i, scenario] of scenarios.entries()) {
      const result = run.scenarios[i];
      if (
        result === undefined ||
        round > attemptsOf(scenario) ||
        (scenario.gate === null &&
          result.attempts.length > 0 &&
          scenarioStatus(result.attempts) === "passed")
      ) {
        continue;
      }
      // A skill retry never takes the room a gate run not yet started needs (spec 0086, AC-7a).
      const reserve =
        scenario.gate === null && round > 1
          ? gateReserve()
          : { usd: 0, minutes: 0 };
      const hold = {
        paid: options.agent === "claude",
        spent: run.cost_usd,
        capUsd: scenario.caps.usd,
        capMinutes: scenario.caps.minutes,
        budget: options.runBudget,
        deadline,
      };
      const held: Reason | null =
        stopped ?? holdReason({ ...hold, now: Date.now(), reserve });
      // Only a stop without a reservation ends the run; a held skill retry leaves room for the gate runs.
      if (held !== null && reserve.usd === 0 && reserve.minutes === 0) {
        stopped = held;
      }
      if (held !== null) {
        result.attempts.push(
          attemptOf(
            round,
            "error",
            held,
            held === "run_budget"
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
        // The retry passes the same budget and time guard as any attempt.
        const retryHeld = holdReason({
          ...hold,
          spent: run.cost_usd,
          now: Date.now() + 30_000,
          reserve,
        });
        if (retryHeld === null) {
          console.log(`  api_error, retrying once in 30 seconds`);
          await new Promise((r) => setTimeout(r, 30_000));
          attempt = await runAttempt(shared, scenario, round);
          run.cost_usd += attempt.cost_usd;
        } else {
          attempt = attemptOf(
            round,
            "error",
            retryHeld,
            retryHeld === "run_budget"
              ? "the api_error retry would pass the run budget"
              : "the api_error retry would pass the run's time limit",
          );
        }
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

/** A folder as given and as its real path (on macOS the temp folder is `/var/...`, really `/private/var/...`). */
function realWorks(dir: string): string[] {
  try {
    return [...new Set([dir, realpathSync(dir)])];
  } catch {
    return [dir];
  }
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
