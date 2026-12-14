import assert from "node:assert/strict";
import { existsSync, mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";

import { agentArgs, classify, redactJson, skillUse } from "../src/agent.ts";
import { secretsInClient } from "../src/checks.ts";
import { agentEnv, withoutApiKey } from "../src/env.ts";
import { parseOptions, selectScenarios, UsageError } from "../src/eval.ts";
import { Redactor } from "../src/redact.ts";
import {
  bareSeedProblems,
  leakScan,
  scenarioStatus,
  summaryMarkdown,
  transcriptMarkdown,
  type AttemptResult,
  type RunResult,
} from "../src/report.ts";
import type { Scenario } from "../src/scenario.ts";
import { pinSdks } from "../src/workdir.ts";

const caps = { turns: 60, minutes: 20, usd: 0.75 };

test("the agent environment is an allow list: no GitHub, Actions, runner or cloud variable survives (AC-6)", () => {
  const env = agentEnv({
    base: {
      PATH: "/usr/bin",
      LANG: "en_US.UTF-8",
      CI: "true",
      GITHUB_TOKEN: "ghs_secret",
      ACTIONS_RUNTIME_TOKEN: "x",
      ACTIONS_ID_TOKEN_REQUEST_URL: "x",
      RUNNER_TEMP: "/tmp",
      AWS_SECRET_ACCESS_KEY: "x",
      ANTHROPIC_API_KEY: "from-runner",
      PUB_CACHE: "/cache/pub",
      USER: "maintainer",
    },
    binDir: "/a/bin",
    home: "/a/home",
    localSignIn: false,
    tmp: "/a/tmp",
    url: "http://127.0.0.1:1",
    project: "prj_1",
    token: "ora_1",
    configDir: "/a/config",
    evalId: "abcdef",
    apiKey: "sk-ant-key",
    extra: { ORVANO_SERVER_KEY: "ork_1" },
  });
  for (const name of Object.keys(env)) {
    assert.ok(
      !/^(GITHUB_|ACTIONS_|RUNNER_|AWS_|CI$)/.test(name),
      `${name} leaked`,
    );
  }
  assert.equal(env.PATH, "/a/bin:/usr/bin");
  assert.equal(env.HOME, "/a/home");
  assert.equal(env.ANTHROPIC_API_KEY, "sk-ant-key");
  assert.equal(env.PUB_CACHE, "/cache/pub");
  assert.equal(env.ORVANO_TOKEN, "ora_1");
  assert.equal(env.ORVANO_SERVER_KEY, "ork_1");
  assert.equal(withoutApiKey(env).ANTHROPIC_API_KEY, undefined);
  assert.equal(env.ORVANO_CONFIG_DIR, "/a/config");
  assert.equal(env.USER, undefined, "USER only in local sign in mode");
  const signedIn = agentEnv({
    base: { USER: "maintainer" },
    binDir: "/a/bin",
    home: "/a/home",
    localSignIn: true,
    tmp: "/a/tmp",
    url: "u",
    project: "p",
    token: null,
    configDir: "/a/config",
    evalId: "e",
    apiKey: null,
    extra: {},
  });
  assert.equal(
    signedIn.ORVANO_TOKEN,
    undefined,
    "a signed in CLI gets no ORVANO_TOKEN, which would win over the login",
  );
  assert.equal(
    signedIn.USER,
    "maintainer",
    "local sign in mode passes USER, so Claude Code finds the login in the keychain",
  );
});

test("the agent command line carries the caps, the model and no --bare (AC-5)", () => {
  const args = agentArgs("claude-sonnet-5-5", caps);
  assert.ok(!args.includes("--bare"));
  assert.deepEqual(args.slice(0, 3), ["-p", "--model", "claude-sonnet-5-5"]);
  assert.equal(args[args.indexOf("--max-turns") + 1], "60");
  assert.equal(args[args.indexOf("--max-budget-usd") + 1], "0.75");
  assert.equal(
    args[args.indexOf("--disallowedTools") + 1],
    "WebFetch,WebSearch",
  );
  assert.equal(
    args[args.indexOf("--permission-mode") + 1],
    "bypassPermissions",
  );
});

const tool = (name: string, input: Record<string, unknown>): unknown => ({
  type: "assistant",
  message: { content: [{ type: "tool_use", name, input }] },
});

test("a Skill call or a Read that failed loads nothing, so it is not skill use (AC-8)", () => {
  const call = (id: string, name: string, input: Record<string, unknown>) => ({
    type: "assistant",
    message: { content: [{ type: "tool_use", id, name, input }] },
  });
  const answer = (id: string, isError: boolean, content: string) => ({
    type: "user",
    message: {
      content: [
        { type: "tool_result", tool_use_id: id, is_error: isError, content },
      ],
    },
  });
  // The run that found this: the skill was missing from the work folder, the call failed, the agent went on alone.
  assert.equal(
    skillUse(
      [
        call("toolu_1", "Skill", { skill: "orvano-quickstart" }),
        answer(
          "toolu_1",
          true,
          "<tool_use_error>Unknown skill: orvano-quickstart</tool_use_error>",
        ),
        call("toolu_2", "Read", {
          file_path: "/w/.claude/skills/orvano-quickstart/SKILL.md",
        }),
        answer("toolu_2", true, "File does not exist."),
      ],
      "orvano-quickstart",
    ),
    null,
  );
  assert.equal(
    skillUse(
      [
        call("toolu_1", "Skill", { skill: "orvano-quickstart" }),
        answer("toolu_1", true, "Unknown skill"),
        call("toolu_3", "Skill", { skill: "orvano-quickstart" }),
        answer("toolu_3", false, "Launching skill: orvano-quickstart"),
      ],
      "orvano-quickstart",
    ),
    "Skill orvano-quickstart",
    "a later call that worked counts",
  );
});

test("skill use is found from a Skill call, a Read of SKILL.md or a Bash command naming it (AC-8)", () => {
  assert.equal(
    skillUse(
      [tool("Skill", { skill: "orvano-quickstart" })],
      "orvano-quickstart",
    ),
    "Skill orvano-quickstart",
  );
  assert.equal(
    skillUse(
      [tool("Skill", { skill: "project:orvano-quickstart" })],
      "orvano-quickstart",
    ),
    "Skill project:orvano-quickstart",
  );
  assert.equal(
    skillUse(
      [
        tool("Read", {
          file_path: "/tmp/w/.claude/skills/orvano-quickstart/SKILL.md",
        }),
      ],
      "orvano-quickstart",
    ),
    "Read .claude/skills/orvano-quickstart/SKILL.md",
  );
  assert.ok(
    skillUse(
      [
        tool("Bash", {
          command: "cat .claude/skills/orvano-quickstart/SKILL.md",
        }),
      ],
      "orvano-quickstart",
    )?.startsWith("Bash"),
  );
  assert.equal(
    skillUse(
      [
        tool("Skill", { skill: "orvano-permissions" }),
        tool("Read", { file_path: "README.md" }),
      ],
      "orvano-quickstart",
    ),
    null,
  );
});

test("a run is classified from its result line: caps, cost and an API refusal (AC-5, AC-13)", () => {
  const said = {
    type: "assistant",
    message: { content: [{ type: "text", text: "hi" }] },
  };
  const result = (
    subtype: string,
    extra: Record<string, unknown> = {},
  ): unknown => ({
    type: "result",
    subtype,
    is_error: subtype !== "success",
    num_turns: 12,
    total_cost_usd: 0.4,
    ...extra,
  });
  assert.deepEqual(classify([said, result("success")], caps, false), {
    cap: null,
    turns: 12,
    costUsd: 0.4,
    costKnown: true,
    apiError: null,
  });
  assert.equal(
    classify([said, result("error_max_turns")], caps, false).cap,
    "turns",
  );
  assert.equal(
    classify([said, result("error_max_budget_usd")], caps, false).cap,
    "usd",
  );
  const killed = classify([said], caps, true);
  assert.equal(killed.cap, "minutes");
  assert.equal(killed.costUsd, 0.75);
  assert.equal(killed.costKnown, false);
  assert.match(
    classify(
      [
        result("error_during_execution", {
          result: "overloaded",
          num_turns: 0,
        }),
      ],
      caps,
      false,
    ).apiError ?? "",
    /overloaded/,
  );
  assert.equal(classify([], caps, false).apiError, "no result line");
  // Claude Code's own "Not logged in" comes as a synthetic assistant message and a result that is an error with one
  // turn: the model never answered, so it is a refusal, not a failed try.
  const notSignedIn = classify(
    [
      {
        type: "assistant",
        error: "authentication_failed",
        message: {
          model: "<synthetic>",
          content: [
            { type: "text", text: "Not logged in · Please run /login" },
          ],
        },
      },
      result("success", {
        is_error: true,
        num_turns: 1,
        total_cost_usd: 0,
        result: "Not logged in · Please run /login",
      }),
    ],
    caps,
    false,
  );
  assert.match(notSignedIn.apiError ?? "", /Not logged in/);
});

test("stream events are redacted string by string, so the JSON stays whole (AC-15)", () => {
  const redactor = new Redactor();
  redactor.register("ora_REGISTEREDVALUE1234567890");
  const event = {
    message: {
      content: [
        {
          text: 'token "ora_REGISTEREDVALUE1234567890" and Bearer abc.def.ghi',
        },
      ],
    },
    n: 3,
  };
  const clean = JSON.stringify(redactJson(event, redactor));
  assert.ok(!clean.includes("REGISTEREDVALUE"));
  assert.doesNotThrow(() => JSON.parse(clean) as unknown);
  assert.match(
    transcriptMarkdown([
      {
        type: "assistant",
        message: { content: [{ type: "text", text: "Done." }] },
      },
    ]),
    /\*\*Agent:\*\* Done\./,
  );
});

const attempt = (
  status: AttemptResult["status"],
  extra: Partial<AttemptResult> = {},
): AttemptResult => ({
  n: 1,
  status,
  reason: status === "passed" ? null : "check_failed",
  cap: null,
  turns: 0,
  cost_usd: 0,
  cost_known: true,
  duration_s: 0,
  approvals: [],
  skills_used: [],
  mcp_tools: {},
  app_digest: null,
  steps: [],
  note: null,
  ...extra,
});

test("a scenario passes if any attempt passed, fails if any failed, else errors (AC-13)", () => {
  assert.equal(
    scenarioStatus([attempt("failed"), attempt("passed")]),
    "passed",
  );
  assert.equal(scenarioStatus([attempt("error"), attempt("failed")]), "failed");
  assert.equal(scenarioStatus([attempt("error"), attempt("error")]), "error");
  assert.equal(scenarioStatus([attempt("skipped")]), "skipped");
  assert.equal(scenarioStatus([]), "error");
});

test("the no agent self test needs a failed step besides skill_used (AC-12)", () => {
  const fail = (name: string) => ({
    name,
    status: "failed" as const,
    detail: "",
  });
  const pass = (name: string) => ({
    name,
    status: "passed" as const,
    detail: "",
  });
  const scenario = (name: string, attempts: AttemptResult[]) => ({
    name,
    skill: `orvano-${name}`,
    status: scenarioStatus(attempts),
    attempts,
  });
  assert.deepEqual(
    bareSeedProblems([
      scenario("good", [
        attempt("failed", {
          steps: [fail("skill_used"), pass("build"), fail("table_exists")],
        }),
      ]),
      scenario("build", [
        attempt("failed", { steps: [fail("skill_used"), fail("build")] }),
      ]),
      scenario("only_skill", [
        attempt("failed", {
          steps: [fail("skill_used"), pass("build"), pass("table_exists")],
        }),
      ]),
      scenario("setup", [attempt("error", { reason: "setup_failed" })]),
      scenario("passed", [
        attempt("passed", { steps: [pass("table_exists")] }),
      ]),
    ]),
    ["only_skill", "setup", "passed"],
  );
});

test("the summary names each failed scenario's first failed step (AC-14)", () => {
  const run: RunResult = {
    format: 1,
    commit: "a".repeat(40),
    mode: "ci",
    partial: false,
    agent: {
      name: "claude-code",
      version: "2.1.345",
      model: "claude-sonnet-5-5",
      kind: "claude",
    },
    started_at: "",
    finished_at: "",
    cost_usd: 1.2,
    run_budget_usd: 12,
    error: null,
    scenarios: [
      {
        name: "quickstart",
        skill: "orvano-quickstart",
        status: "passed",
        attempts: [attempt("passed")],
      },
      {
        name: "permissions",
        skill: "orvano-permissions",
        status: "failed",
        attempts: [
          attempt("failed", {
            steps: [
              { name: "skill_used", status: "passed", detail: "x" },
              {
                name: "owner_only",
                status: "failed",
                detail: "b read a's note",
              },
            ],
          }),
        ],
      },
    ],
  };
  const md = summaryMarkdown(run);
  assert.match(md, /1 of 2 passed/);
  assert.match(
    md,
    /\| permissions \| orvano-permissions \| failed \| 1 \| 0\.00 \| owner_only: b read a's note \|/,
  );
  assert.match(md, /### permissions: failed/);
});

test("the leak scan deletes every file holding a registered value (AC-15)", () => {
  const dir = mkdtempSync(join(tmpdir(), "leak-"));
  mkdirSync(join(dir, "a"));
  writeFileSync(
    join(dir, "a", "check.log"),
    "the key ork_LEAKEDVALUE123456 was here",
  );
  writeFileSync(join(dir, "a", "build.log"), "clean");
  assert.deepEqual(leakScan(dir, ["ork_LEAKEDVALUE123456"]), [
    join("a", "check.log"),
  ]);
  assert.ok(!existsSync(join(dir, "a", "check.log")));
  assert.ok(existsSync(join(dir, "a", "build.log")));
});

test("the secret scan finds keys only under client paths, never in .env files or node_modules (AC-11)", () => {
  const dir = mkdtempSync(join(tmpdir(), "scan-"));
  mkdirSync(join(dir, "app", "node_modules"), { recursive: true });
  mkdirSync(join(dir, "server"));
  writeFileSync(
    join(dir, "app", "page.tsx"),
    'const k = "ork_ABCDEFGHIJKLMNOPQRSTUV";',
  );
  writeFileSync(
    join(dir, "app", "node_modules", "x.js"),
    "ora_ABCDEFGHIJKLMNOPQRSTUV",
  );
  writeFileSync(join(dir, "app", ".env.local"), "ora_ABCDEFGHIJKLMNOPQRSTUV");
  writeFileSync(join(dir, "server", "key.ts"), "ork_ABCDEFGHIJKLMNOPQRSTUV");
  assert.deepEqual(secretsInClient(dir, ["app/**"]), [
    "app/page.tsx holds a server key",
  ]);
});

test("the SDK pin overrides orvano in pnpm and Dart (AC-4)", async () => {
  const dir = mkdtempSync(join(tmpdir(), "pin-"));
  writeFileSync(join(dir, "package.json"), "{}");
  writeFileSync(join(dir, "pubspec.yaml"), "name: app\n");
  pinSdks(dir, {
    tsTarball: "/sdk/orvano.tgz",
    dartOrvano: "/sdk/dart/orvano",
    dartFlutter: "/sdk/dart/orvano_flutter",
  });
  const { readFileSync } = await import("node:fs");
  assert.match(
    readFileSync(join(dir, "pnpm-workspace.yaml"), "utf8"),
    /overrides:\n {2}orvano: "file:\/sdk\/orvano\.tgz"/,
  );
  assert.match(
    readFileSync(join(dir, "pubspec.yaml"), "utf8"),
    /dependency_overrides:\n {2}orvano:\n {4}path: \/sdk\/dart\/orvano\n {2}orvano_flutter:/,
  );
});

test("options: --cli is required, --agent is checked, --only picks scenarios (AC-2)", () => {
  const now = new Date("2026-12-14T10:00:00Z");
  assert.throws(() => parseOptions(["run"], {}, now), UsageError);
  assert.throws(
    () => parseOptions(["run", "--cli", "x", "--agent", "codex"], {}, now),
    UsageError,
  );
  assert.throws(
    () => parseOptions(["run", "--cli", "x", "--nope"], {}, now),
    UsageError,
  );
  const o = parseOptions(
    ["run", "--cli", "x", "--only", "a,b", "--run-budget", "5"],
    { CI: "true" },
    now,
  );
  assert.deepEqual(o.only, ["a", "b"]);
  assert.equal(o.runBudget, 5);
  assert.equal(o.keepWork, false);
  assert.match(o.out, /skills-eval-20261214T100000Z$/);
  assert.equal(o.noSkills, false);
  const d = parseOptions(["run", "--cli", "x", "--no-skills"], {}, now);
  assert.equal(d.runBudget, 20, "spec 0086, AC-14: the default run budget");
  assert.equal(d.noSkills, true);
  const scenarios = [
    { name: "a", skill: "orvano-a", gate: null },
    { name: "ref", skill: null, gate: null },
    { name: "board", skill: null, gate: { runs: 3, passes: 2 } },
  ] as Scenario[];
  assert.deepEqual(
    selectScenarios(scenarios, null).map((s) => s.name),
    ["a", "board"],
    "spec 0086, AC-6: a gate scenario runs in a full run, a plain skill: null one does not",
  );
  assert.deepEqual(
    selectScenarios(scenarios, ["ref"]).map((s) => s.name),
    ["ref"],
  );
  assert.throws(() => selectScenarios(scenarios, ["zzz"]), UsageError);
});
