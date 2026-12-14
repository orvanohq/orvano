import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";

import {
  coverageProblems,
  readScenario,
  ScenarioError,
  scenarioNames,
  skillNames,
  type Scenario,
} from "../src/scenario.ts";

const toolRoot = new URL("..", import.meta.url).pathname;
const repoRoot = join(toolRoot, "..", "..");

function fixture(
  json: unknown,
  files: Record<string, string> = {},
): { dir: string; seeds: string } {
  const root = mkdtempSync(join(tmpdir(), "scenario-test-"));
  const seeds = join(root, "seeds");
  mkdirSync(join(seeds, "next-bare"), { recursive: true });
  const dir = join(root, "sample");
  mkdirSync(join(dir, "solution"), { recursive: true });
  writeFileSync(join(dir, "scenario.json"), JSON.stringify(json));
  writeFileSync(join(dir, "prompt.md"), "Use the `orvano-quickstart` skill.\n");
  writeFileSync(
    join(dir, "check.ts"),
    "export default async function check() {}\n",
  );
  for (const [name, text] of Object.entries(files)) {
    writeFileSync(join(dir, name), text);
  }
  return { dir, seeds };
}

const valid = {
  skill: "orvano-quickstart",
  seed: "next-bare",
  setup: {
    users: ["a"],
    steps: [
      { migrate: [{ type: "create_table", table: "notes" }] },
      { rows: { table: "notes", as: "a", values: [{ title: "x" }] } },
      { bucket: { name: "avatars" } },
    ],
  },
  env_file: { EVAL_EMAIL: "user:a:email", ORVANO_SERVER_KEY: "server_key" },
  caps: { turns: 60, minutes: 20, usd: 0.75 },
  build: ["pnpm install", "pnpm build"],
  start: { command: "pnpm start" },
  client_paths: ["app/**"],
};

function problems(json: unknown, files?: Record<string, string>): string {
  const { dir, seeds } = fixture(json, files);
  try {
    readScenario(dir, "sample", seeds);
    return "";
  } catch (error) {
    assert.ok(error instanceof ScenarioError);
    return error.message;
  }
}

test("a valid scenario reads with its defaults", () => {
  const { dir, seeds } = fixture(valid);
  const s = readScenario(dir, "sample", seeds);
  assert.equal(s.skill, "orvano-quickstart");
  assert.equal(s.seed, join(seeds, "next-bare"));
  assert.equal(s.attempts, 2);
  assert.equal(s.buildMinutes, 10);
  assert.equal(s.agentAdmin, false);
  assert.equal(s.start, "pnpm start");
  assert.deepEqual(s.setup.users, ["a"]);
  assert.equal(s.setup.steps.length, 3);
  assert.equal(s.envFile.EVAL_EMAIL, "user:a:email");
});

test("an unknown member, a wrong type and a missing member name the file and the path", () => {
  const noCaps: Partial<typeof valid> = { ...valid };
  delete noCaps.caps;
  const message = problems({ ...noCaps, approvals: "leave", attempts: "two" });
  assert.match(
    message,
    /scenarios\/sample\/scenario\.json \$\.approvals: is not a member of the format/,
  );
  assert.match(message, /\$\.attempts: must be an integer/);
  assert.match(message, /\$\.caps: is required|\$\.caps: must be an object/);
});

test("caps out of range are refused", () => {
  const message = problems({
    ...valid,
    caps: { turns: 0, minutes: 61, usd: 1.5 },
  });
  assert.match(message, /\$\.caps\.turns: must be between 1 and 200/);
  assert.match(message, /\$\.caps\.minutes: must be between 1 and 60/);
  assert.match(message, /\$\.caps\.usd: must be between 0.05 and 1/);
});

test("a credential shaped value anywhere is refused", () => {
  assert.match(
    problems({ ...valid, env: { SOME_KEY: "ork_ABCDEFGHIJKLMNOPQRSTUVWX" } }),
    /shaped like a credential/,
  );
});

test("reserved environment names and bad references are refused", () => {
  const message = problems({
    ...valid,
    env: { ORVANO_TOKEN: "x", lower: "y" },
    env_file: { A: "user:z:email", B: "nope" },
  });
  assert.match(message, /\$\.env\.ORVANO_TOKEN: is set by the runner/);
  assert.match(message, /\$\.env\.lower: the name must match/);
  assert.match(
    message,
    /\$\.env_file\.A: names user z, who is not in setup\.users/,
  );
  assert.match(message, /\$\.env_file\.B: must be a reference/);
  const pinned = problems({
    ...valid,
    env_file: { ORVANO_URL: "url", ORVANO_PROJECT: "url" },
  });
  assert.doesNotMatch(pinned, /env_file\.ORVANO_URL/);
  assert.match(
    pinned,
    /\$\.env_file\.ORVANO_PROJECT: is set by the runner; in env_file it may only be "project"/,
  );
});

test("rows may be inserted only as the server or a setup user", () => {
  const message = problems({
    ...valid,
    setup: { steps: [{ rows: { table: "t", as: "b", values: [{}] } }] },
  });
  assert.match(
    message,
    /\$\.setup\.steps\[0\]\.rows\.as: must be "server" or a user/,
  );
});

test("a missing seed, solution or skill mention is refused", () => {
  assert.match(
    problems({ ...valid, seed: "nowhere" }),
    /names seeds\/nowhere, which does not exist/,
  );
  assert.match(
    problems({ ...valid, skill: "orvano-permissions" }),
    /must name the skill as `orvano-permissions`/,
  );
});

test("coverage: each skill exactly one scenario, and no scenario names a missing skill", () => {
  const scenario = (name: string, skill: string | null): Scenario =>
    ({ name, skill }) as Scenario;
  assert.deepEqual(
    coverageProblems(
      [
        scenario("a", "orvano-x"),
        scenario("b", "orvano-x"),
        scenario("c", "orvano-z"),
        scenario("ref", null),
      ],
      ["orvano-x", "orvano-y"],
    ),
    [
      "skill orvano-x has 2 scenarios: a, b",
      "skill orvano-y has no scenario",
      "scenario c names orvano-z, which is not in skills/",
    ],
  );
});

test("every committed scenario reads, and every skill in skills/ has exactly one (AC-1)", () => {
  const scenariosDir = join(toolRoot, "scenarios");
  const all = scenarioNames(scenariosDir).map((name) =>
    readScenario(join(scenariosDir, name), name, join(toolRoot, "seeds")),
  );
  assert.deepEqual(
    coverageProblems(all, skillNames(join(repoRoot, "skills"))),
    [],
  );
});

const gateScenario = {
  ...valid,
  skill: null,
  gate: { runs: 3, passes: 2 },
  caps: { turns: 250, minutes: 45, usd: 3 },
};
const neutralPrompt = { "prompt.md": "Build a board app on Orvano.\n" };

function gateProblems(json: unknown, prompt = neutralPrompt): string {
  const { dir, seeds } = fixture(json, prompt);
  try {
    readScenario(dir, "sample", seeds, [
      "orvano-quickstart",
      "orvano-realtime",
    ]);
    return "";
  } catch (error) {
    assert.ok(error instanceof ScenarioError);
    return error.message;
  }
}

test("a gate scenario reads with its rule and wide caps (spec 0086, AC-1)", () => {
  const { dir, seeds } = fixture(gateScenario, neutralPrompt);
  const s = readScenario(dir, "sample", seeds, ["orvano-quickstart"]);
  assert.deepEqual(s.gate, { runs: 3, passes: 2 });
  assert.equal(s.skill, null);
  assert.equal(s.caps.usd, 3);
  assert.equal(
    readScenario(fixture(valid).dir, "sample", fixture(valid).seeds).gate,
    null,
  );
});

test("the reader refuses a gate beside a skill or attempts, or with passes over runs (AC-1)", () => {
  assert.match(
    gateProblems({ ...gateScenario, skill: "orvano-quickstart" }),
    /\$\.gate/,
  );
  assert.match(gateProblems({ ...gateScenario, attempts: 2 }), /\$\.attempts/);
  assert.match(
    gateProblems({ ...gateScenario, gate: { runs: 3, passes: 4 } }),
    /\$\.gate\.passes/,
  );
  assert.match(
    gateProblems({ ...gateScenario, gate: { runs: 6, passes: 2 } }),
    /\$\.gate\.runs/,
  );
  assert.match(
    gateProblems({ ...gateScenario, gate: { runs: 3 } }),
    /\$\.gate/,
  );
});

test("a gate scenario's caps may reach 400 turns, 90 minutes and 5 USD, no further (AC-1)", () => {
  assert.equal(
    gateProblems({
      ...gateScenario,
      caps: { turns: 400, minutes: 90, usd: 5 },
    }),
    "",
  );
  assert.match(
    gateProblems({
      ...gateScenario,
      caps: { turns: 401, minutes: 91, usd: 5.5 },
    }),
    /\$\.caps\.turns[\s\S]*\$\.caps\.minutes[\s\S]*\$\.caps\.usd/,
  );
  // A skill scenario keeps the narrow caps.
  assert.match(
    problems({ ...valid, caps: { turns: 250, minutes: 20, usd: 0.75 } }),
    /\$\.caps\.turns/,
  );
});

test("a gate prompt must not name a skill (AC-2)", () => {
  assert.match(
    gateProblems(gateScenario, {
      "prompt.md": "Read orvano-realtime first.\n",
    }),
    /must not name the skill orvano-realtime/,
  );
  assert.match(
    gateProblems(gateScenario, { "prompt.md": "Use `orvano-quickstart`.\n" }),
    /must not name the skill orvano-quickstart/,
  );
  // A longer name that only starts with a skill's name is not the skill.
  assert.equal(
    gateProblems(gateScenario, {
      "prompt.md": "Use the orvano-realtime-x tool.\n",
    }),
    "",
  );
});
