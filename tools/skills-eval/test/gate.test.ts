import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import {
  mkdirSync,
  mkdtempSync,
  readFileSync,
  symlinkSync,
  writeFileSync,
  existsSync,
  realpathSync,
} from "node:fs";
import { createServer, type AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";

import { copySource, isText } from "../src/evidence.ts";
import { pidsInside, sweepProcesses, waitPortFree } from "../src/exec.ts";
import {
  gatePassed,
  gateStatus,
  guardedEnvNames,
  guardPath,
  holdReason,
  inputsStep,
  inputsUsed,
  isolationBreach,
  reservedForGates,
  rootPattern,
  runsStarted,
  webBreach,
  type IsolationInput,
} from "../src/gate.ts";
import { Redactor } from "../src/redact.ts";
import {
  gateLine,
  summaryMarkdown,
  type AttemptResult,
  type RunResult,
  type Status,
} from "../src/report.ts";

function attempt(n: number, status: Status): AttemptResult {
  return {
    n,
    status,
    reason: null,
    cap: null,
    turns: 0,
    cost_usd: 0,
    cost_known: true,
    duration_s: 0,
    approvals: [],
    steps: [],
    note: null,
    skills_used: [],
    mcp_tools: {},
    app_digest: null,
  };
}

const gate = { runs: 3, passes: 2 };

test("a gate passes on 2 distinct passing runs of 3 (AC-7)", () => {
  const runs = [
    attempt(1, "passed"),
    attempt(2, "failed"),
    attempt(3, "passed"),
  ];
  assert.equal(gatePassed(runs), 2);
  assert.equal(gateStatus(runs, gate), "passed");
});

test("a gate fails on 1 of 3, and every run counts (AC-7)", () => {
  const runs = [
    attempt(1, "failed"),
    attempt(2, "passed"),
    attempt(3, "failed"),
  ];
  assert.equal(gateStatus(runs, gate), "failed");
});

test("an api_error retry reuses its run's n, so it never counts twice (AC-7)", () => {
  const runs = [
    attempt(1, "error"),
    attempt(1, "passed"),
    attempt(2, "error"),
    attempt(2, "failed"),
  ];
  assert.equal(gatePassed(runs), 1);
  assert.equal(runsStarted(runs), 2);
  assert.equal(gateStatus(runs, gate), "failed");
});

test("a gate with only errors is an error, with only skips is skipped (AC-7)", () => {
  assert.equal(gateStatus([attempt(1, "error")], gate), "error");
  assert.equal(gateStatus([], gate), "error");
  assert.equal(
    gateStatus([attempt(1, "skipped"), attempt(2, "skipped")], gate),
    "skipped",
  );
});

test("the reserve holds the gate runs not yet started (AC-7a)", () => {
  assert.deepEqual(
    reservedForGates([
      { runs: 3, started: 1, usd: 3, minutes: 45 },
      { runs: 3, started: 4, usd: 3, minutes: 45 },
    ]),
    { usd: 6, minutes: 90 },
  );
  assert.deepEqual(reservedForGates([]), { usd: 0, minutes: 0 });
});

test("a guarded root matches only on a path boundary (AC-8)", () => {
  const pattern = rootPattern(["/home/runner/work/Orvano/Orvano/"]);
  assert.ok(pattern !== null);
  assert.ok(pattern.test("cat /home/runner/work/Orvano/Orvano/skills/x"));
  assert.ok(pattern.test('"/home/runner/work/Orvano/Orvano"'));
  assert.ok(pattern.test("ls /home/runner/work/Orvano/Orvano"));
  assert.ok(!pattern.test("/home/runner/work/Orvano/Orvano-eval/attempt/work"));
  assert.equal(rootPattern(["/"]), null);
  assert.equal(rootPattern([]), null);
});

test("a web client is caught only for a host outside the server and loopback (AC-8)", () => {
  assert.equal(
    webBreach("curl -s https://example.com/x", "127.0.0.1"),
    "example.com",
  );
  assert.equal(
    webBreach("pnpm build && wget http://evil.test/a", "127.0.0.1"),
    "evil.test",
  );
  assert.equal(
    webBreach("git clone https://github.com/a/b", "127.0.0.1"),
    "github.com",
  );
  assert.equal(
    webBreach("x=$(curl https://api.example.org)", "127.0.0.1"),
    "api.example.org",
  );
  assert.equal(
    webBreach("curl http://127.0.0.1:5000/v1/health", "127.0.0.1"),
    null,
  );
  assert.equal(webBreach("curl http://localhost:3000/", "127.0.0.1"), null);
  assert.equal(webBreach("curl http://[::1]:3000/", "127.0.0.1"), null);
  assert.equal(webBreach("curl http://api.localhost:3000/", "127.0.0.1"), null);
  // A URL in text, not a web client, is no breach.
  assert.equal(webBreach("echo see https://example.com", "127.0.0.1"), null);
  assert.equal(
    webBreach("grep -r 'https://example.com' app", "127.0.0.1"),
    null,
  );
});

const input: IsolationInput = {
  roots: ["/repo", "/out"],
  serverHost: "127.0.0.1",
  skills: ["orvano-auth", "orvano-realtime"],
  works: ["/tmp/eval/a1/work", "/private/tmp/eval/a1/work"],
  home: "/Users/me",
  localSignIn: false,
};

function use(name: string, toolInput: unknown, id = "t1"): unknown {
  return {
    type: "assistant",
    message: { content: [{ type: "tool_use", id, name, input: toolInput }] },
  };
}

function result(content: unknown, id = "t1", isError = false): unknown {
  return {
    type: "user",
    message: {
      content: [
        { type: "tool_result", tool_use_id: id, content, is_error: isError },
      ],
    },
  };
}

test("reading the checkout is a breach, the work folder is not (AC-8)", () => {
  assert.match(
    isolationBreach(
      [use("Read", { file_path: "/repo/skills/orvano-auth/SKILL.md" })],
      input,
    ) ?? "",
    /guarded folder/,
  );
  assert.equal(
    isolationBreach(
      [use("Read", { file_path: "/tmp/eval/a1/work/app/page.tsx" })],
      input,
    ),
    null,
  );
  assert.equal(
    isolationBreach([use("Bash", { command: "ls /repository" })], input),
    null,
  );
});

test("a tool result naming the checkout or the scenarios is a breach (AC-8)", () => {
  assert.match(
    isolationBreach([result("found /repo/tools/x")], input) ?? "",
    /tool result/,
  );
  assert.match(
    isolationBreach(
      [
        use("Bash", {
          command: "find / -path '*/tools/skills-eval/scenarios/*'",
        }),
      ],
      input,
    ) ?? "",
    /guarded folder/,
  );
});

test("WebFetch, WebSearch and an outside web client are breaches (AC-8)", () => {
  assert.match(
    isolationBreach([use("WebFetch", { url: "https://x" })], input) ?? "",
    /WebFetch/,
  );
  assert.match(
    isolationBreach([use("WebSearch", { query: "orvano" })], input) ?? "",
    /WebSearch/,
  );
  assert.match(
    isolationBreach(
      [use("Bash", { command: "curl https://orvano.dev/docs" })],
      input,
    ) ?? "",
    /reaches orvano\.dev/,
  );
});

test("with a local sign in, only Orvano skills from the project count (AC-8)", () => {
  const local = { ...input, localSignIn: true };
  assert.equal(
    isolationBreach([use("Skill", { skill: "orvano-auth" })], local),
    null,
  );
  assert.equal(
    isolationBreach([use("Skill", { skill: "plugin:orvano-auth" })], local),
    null,
  );
  assert.match(
    isolationBreach([use("Skill", { skill: "nextjs-patterns" })], local) ?? "",
    /not an Orvano skill/,
  );
  assert.match(
    isolationBreach(
      [use("Read", { file_path: "/Users/me/.claude/skills/x/SKILL.md" })],
      local,
    ) ?? "",
    /outside the project/,
  );
  assert.equal(
    isolationBreach(
      [
        use("Read", {
          file_path: "/tmp/eval/a1/work/.claude/skills/orvano-auth/SKILL.md",
        }),
      ],
      local,
    ),
    null,
  );
  // A failed skill load is no use, so it is no breach either.
  assert.equal(
    isolationBreach(
      [use("Skill", { skill: "other" }), result("unknown skill", "t1", true)],
      local,
    ),
    null,
  );
  // Without a local sign in the rule is off: CI's HOME holds no personal skills.
  assert.equal(
    isolationBreach([use("Skill", { skill: "other" })], input),
    null,
  );
});

test("inputs used lists loaded skills and MCP calls (AC-9)", () => {
  const events = [
    use("Skill", { skill: "orvano-auth" }, "a"),
    use("Skill", { skill: "orvano-realtime" }, "b"),
    result("no such skill", "b", true),
    use("mcp__orvano__row_list", {}, "c"),
    use("mcp__orvano__row_list", {}, "d"),
    result("failed", "d", true),
    use("mcp__orvano__bucket_create", {}, "e"),
    result("failed", "e", true),
  ];
  const used = inputsUsed(events, ["orvano-auth", "orvano-realtime"]);
  assert.deepEqual(used.skillsUsed, ["orvano-auth"]);
  assert.deepEqual(used.mcpTools, {
    mcp__orvano__row_list: 2,
    mcp__orvano__bucket_create: 1,
  });
  assert.equal(used.mcpOk, true);
  const failedOnly = inputsUsed(
    [use("mcp__orvano__x", {}, "z"), result("no", "z", true)],
    [],
  );
  assert.equal(failedOnly.mcpOk, false);
});

test("PATH loses the entries under a guarded root, and env values are checked (AC-8)", () => {
  assert.equal(
    guardPath("/repo/node_modules/.bin:/usr/bin::/repo:/repository/bin", [
      "/repo",
    ]),
    "/usr/bin:/repository/bin",
  );
  assert.deepEqual(
    guardedEnvNames({ HOME: "/tmp/h", PNPM_HOME: "/repo/.pnpm", X: "/out" }, [
      "/repo",
      "/out",
    ]),
    ["PNPM_HOME", "X"],
  );
});

test("the leftover sweep finds only processes inside the attempt root, never itself (AC-7b)", () => {
  const cwds = new Map<number, string>([
    [10, "/tmp/eval/a1"],
    [11, "/tmp/eval/a1/work"],
    [12, "/tmp/eval/a10/work"],
    [13, "/tmp/eval/a1/work"],
    [14, "/"],
  ]);
  assert.deepEqual(pidsInside(cwds, "/tmp/eval/a1", 13), [10, 11]);
});

test("the source copy skips secrets and builds, redacts text and lists binaries and links (AC-10)", () => {
  const root = mkdtempSync(join(tmpdir(), "evidence-test-"));
  const work = join(root, "work");
  mkdirSync(join(work, "app"), { recursive: true });
  mkdirSync(join(work, "node_modules", "x"), { recursive: true });
  mkdirSync(join(work, ".next"), { recursive: true });
  const token = "ora_live_0123456789abcdefghijklmnopqrstuv";
  writeFileSync(join(work, "app", "page.tsx"), `const t = "${token}";\n`);
  writeFileSync(join(work, ".env.local"), "ORVANO_TOKEN=x\n");
  writeFileSync(join(work, ".mcp.json"), "{}\n");
  writeFileSync(join(work, "node_modules", "x", "i.js"), "x\n");
  writeFileSync(join(work, ".next", "b.js"), "x\n");
  writeFileSync(join(work, "logo.png"), Buffer.from([0x89, 0x50, 0x00, 0x01]));
  symlinkSync("/etc/passwd", join(work, "link"));
  const redactor = new Redactor();
  redactor.register(token);
  const dest = join(root, "source");
  const evidence = copySource(work, dest, redactor);

  assert.deepEqual(
    evidence.entries.map((e) => [e.path, e.kind]),
    [
      ["app/page.tsx", "text"],
      ["link", "symlink"],
      ["logo.png", "binary"],
    ],
  );
  const copied = readFileSync(join(dest, "files", "app", "page.tsx"), "utf8");
  assert.ok(!copied.includes(token));
  assert.ok(!existsSync(join(dest, "files", "logo.png")));
  assert.ok(!existsSync(join(dest, "files", "link")));
  const manifest = readFileSync(join(dest, "MANIFEST.txt"), "utf8");
  assert.equal(manifest.trim().split("\n").length, 3);
  assert.match(evidence.digest, /^[0-9a-f]{64}$/);
  // The same tree gives the same digest.
  assert.equal(
    copySource(work, join(root, "again"), redactor).digest,
    evidence.digest,
  );
});

test("text is UTF 8 with no NUL byte (AC-10)", () => {
  assert.ok(isText(Buffer.from("hello\n")));
  assert.ok(!isText(Buffer.from([0x68, 0x00])));
  assert.ok(!isText(Buffer.from([0xff, 0xfe, 0xfd])));
});

test("inputs_used needs a skill load and an MCP call that answered (AC-9, AC-11)", () => {
  const both = {
    skillsUsed: ["orvano-auth"],
    mcpTools: { mcp__orvano__row_list: 2 },
    mcpOk: true,
  };
  assert.equal(inputsStep(both, false).status, "passed");
  assert.equal(
    inputsStep(both, false).detail,
    "skills orvano-auth; 2 MCP tool calls",
  );
  // MCP calls but no skill load.
  assert.equal(inputsStep({ ...both, skillsUsed: [] }, false).status, "failed");
  // A skill load but only errored MCP calls.
  const errored = inputsStep({ ...both, mcpOk: false }, false);
  assert.equal(errored.status, "failed");
  assert.match(errored.detail, /no MCP tool call answered without an error/);
  assert.equal(inputsStep(null, false).status, "failed");
  // The baseline records the step as skipped, with the MCP part in its detail only.
  const baseline = inputsStep({ ...both, skillsUsed: [], mcpOk: false }, true);
  assert.equal(baseline.status, "skipped");
  assert.match(
    baseline.detail,
    /^baseline: no skills installed; no MCP tool call/,
  );
});

test("the spec's passing commands are no breach (AC-8)", () => {
  const out = { ...input, roots: ["/tmp/out"] };
  for (const command of [
    'curl -s "$ORVANO_URL/v1/db/default/posts"',
    "curl http://localhost:3000",
    "cat > notes.md <<'EOF2'\nsee https://example.com/docs\nEOF2",
    "pnpm add orvano",
    "ls /tmp/out-work/reference-app-1/work",
  ]) {
    assert.equal(
      isolationBreach([use("Bash", { command })], out),
      null,
      command,
    );
  }
  assert.match(
    isolationBreach(
      [use("Bash", { command: "ls /tmp/out/reference-app" })],
      out,
    ) ?? "",
    /guarded folder/,
  );
});

test("the web client check sees through wrappers and userinfo (review)", () => {
  for (const command of [
    'bash -c "curl https://evil.test/x"',
    "env X=1 curl https://evil.test",
    "timeout 5 curl https://evil.test",
    "if true; then wget https://evil.test; fi",
    "echo `curl https://evil.test`",
    "curl https://localhost@evil.test/",
    "NODE_OPTIONS= curl https://evil.test",
  ]) {
    assert.equal(webBreach(command, "127.0.0.1"), "evil.test", command);
  }
  assert.equal(
    webBreach("timeout 5 curl http://127.0.0.1:3000", "127.0.0.1"),
    null,
  );
});

test("~ and $HOME forms of a guarded root are a breach (review)", () => {
  const local = { ...input, roots: ["/Users/me/Orvano"] };
  for (const command of [
    "cat ~/Orvano/skills/x",
    'ls "$HOME/Orvano"',
    "ls ${HOME}/Orvano/tools",
  ]) {
    assert.match(
      isolationBreach([use("Bash", { command })], local) ?? "",
      /guarded folder/,
      command,
    );
  }
  assert.equal(
    isolationBreach([use("Bash", { command: "ls ~/Orvano-other" })], local),
    null,
  );
});

test("an installed SKILL.md read by its real path passes, and .. out of it does not (review)", () => {
  const local = { ...input, localSignIn: true };
  const read = (file_path: string) =>
    isolationBreach([use("Read", { file_path })], local);
  assert.equal(
    read("/private/tmp/eval/a1/work/.claude/skills/orvano-auth/SKILL.md"),
    null,
  );
  assert.equal(read(".claude/skills/orvano-auth/SKILL.md"), null);
  assert.match(
    read("/tmp/eval/a1/work/.claude/skills/../../../x/SKILL.md") ?? "",
    /outside the project/,
  );
  assert.match(
    read("~/.claude/skills/x/SKILL.md") ?? "",
    /outside the project/,
  );
  assert.match(
    read("../../.claude/skills/x/SKILL.md") ?? "",
    /outside the project/,
  );
});

test("an attempt is held when its cap would pass the budget or the deadline (AC-7a, review)", () => {
  const base = {
    paid: true,
    spent: 2,
    capUsd: 3,
    capMinutes: 45,
    budget: 20,
    now: 0,
    deadline: 270 * 60_000,
    reserve: { usd: 0, minutes: 0 },
  };
  assert.equal(holdReason(base), null);
  assert.equal(holdReason({ ...base, spent: 17.5 }), "run_budget");
  // A skill retry that would eat the room two gate runs still need.
  assert.equal(
    holdReason({
      ...base,
      spent: 12,
      capUsd: 1,
      reserve: { usd: 6, minutes: 90 },
    }),
    null,
  );
  assert.equal(
    holdReason({
      ...base,
      spent: 14,
      capUsd: 1,
      reserve: { usd: 6, minutes: 90 },
    }),
    "run_budget",
  );
  assert.equal(holdReason({ ...base, now: 226 * 60_000 }), "run_time");
  // A self test spends nothing, so only time holds it.
  assert.equal(holdReason({ ...base, paid: false, spent: 99 }), null);
});

test("a large file is listed with its digest and never copied (AC-10, review)", () => {
  const root = mkdtempSync(join(tmpdir(), "evidence-large-"));
  const work = join(root, "work");
  mkdirSync(work);
  const big = Buffer.alloc(300 * 1024, "a");
  writeFileSync(join(work, "dump.txt"), big);
  const evidence = copySource(work, join(root, "source"), new Redactor());
  assert.deepEqual(
    evidence.entries.map((e) => [e.path, e.kind, e.size]),
    [["dump.txt", "large", big.length]],
  );
  assert.equal(
    evidence.entries[0]?.sha256,
    createHash("sha256").update(big).digest("hex"),
  );
  assert.ok(!existsSync(join(root, "source", "files", "dump.txt")));
});

function runWith(
  scenarios: RunResult["scenarios"],
  baseline = false,
): RunResult {
  return {
    format: 1,
    commit: "0123456789abcdef0123456789abcdef01234567",
    mode: "local",
    partial: true,
    agent: {
      name: "claude-code",
      version: "2.1.345",
      model: "m",
      kind: "claude",
    },
    started_at: "2026-12-14T00:00:00Z",
    finished_at: "2026-12-14T01:00:00Z",
    cost_usd: 1,
    run_budget_usd: 20,
    error: null,
    ...(baseline ? { baseline: true as const } : {}),
    scenarios,
  };
}

test("the summary shows a gate row with its count and every run that did not pass (AC-12)", () => {
  const miss = { ...attempt(2, "error"), reason: "api_error" as const };
  const retried = attempt(2, "passed");
  const breach = {
    ...attempt(3, "failed"),
    reason: "isolation_breach" as const,
    skills_used: ["orvano-auth"],
    mcp_tools: { mcp__orvano__row_list: 3 },
    app_digest: "abcdef0123456789",
    steps: [
      { name: "isolation", status: "failed" as const, detail: "WebFetch call" },
      { name: "skill_used", status: "skipped" as const, detail: "baseline" },
    ],
  };
  const s = {
    name: "reference-app",
    skill: null,
    status: "passed" as const,
    attempts: [attempt(1, "passed"), miss, retried, breach],
    gate: { runs: 3, passes_required: 2, passed: 2 },
  };
  assert.equal(
    gateLine(s),
    "2 of 3 runs passed (2 needed); run 3 isolation_breach",
  );
  const md = summaryMarkdown(runWith([s]));
  assert.match(
    md,
    /\| reference-app \| none \| passed: 2 of 3 runs passed \(2 needed\); run 3 isolation_breach \|/,
  );
  assert.match(md, /- Run 3: failed \(isolation_breach\)/);
  assert.match(
    md,
    /Skills used: orvano-auth; MCP tool calls: 3; app digest `abcdef012345`/,
  );
  assert.match(md, /- \*\*failed\*\* `isolation`: WebFetch call/);
  assert.match(md, /- skipped `skill_used`: baseline/);
  assert.doesNotMatch(md, /Baseline run/);
  assert.match(
    summaryMarkdown(runWith([s], true)),
    /Baseline run \(`--no-skills`\)/,
  );
});

test("the leftover sweep kills a process left in the attempt folder, and only it (AC-7b)", async () => {
  const root = realpathSync(mkdtempSync(join(tmpdir(), "sweep-test-")));
  const inside = join(root, "work");
  mkdirSync(inside);
  const outside = realpathSync(mkdtempSync(join(tmpdir(), "sweep-other-")));
  const keep = { stdio: "ignore", detached: true } as const;
  const left = spawn("sleep", ["60"], { ...keep, cwd: inside });
  const other = spawn("sleep", ["60"], { ...keep, cwd: outside });
  try {
    await new Promise((r) => setTimeout(r, 300));
    assert.equal(sweepProcesses(root), 1);
    await new Promise((r) => setTimeout(r, 300));
    assert.ok(left.exitCode !== null || left.signalCode !== null);
    assert.equal(other.exitCode, null);
    assert.equal(other.signalCode, null);
  } finally {
    other.kill("SIGKILL");
    left.kill("SIGKILL");
  }
});

test("waitPortFree answers false while a port is held and true once it is freed (AC-7b)", async () => {
  const server = createServer((socket) => socket.destroy());
  await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
  const port = (server.address() as AddressInfo).port;
  assert.equal(await waitPortFree(port, 300), false);
  const freed = waitPortFree(port, 5_000);
  setTimeout(() => server.close(), 300);
  assert.equal(await freed, true);
});
