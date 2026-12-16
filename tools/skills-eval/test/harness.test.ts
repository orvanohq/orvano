// The runner's moving parts with no test of their own in runner.test.ts (spec 0081): the agent's stream and caps
// with a stand in `claude`, provisioning and the approval loop against a local stand in server, the /v1 client, the
// work folder and the server file. No Docker, no network beyond 127.0.0.1, no model call.

import assert from "node:assert/strict";
import {
  chmodSync,
  existsSync,
  lstatSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readlinkSync,
  writeFileSync,
} from "node:fs";
import { createServer, type IncomingMessage, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, test } from "node:test";
import { fileURLToPath } from "node:url";

import { claudeVersion, readPin, resultLine, runAgent } from "../src/agent.ts";
import { Api, ApiError, data, jsonField, obj, str } from "../src/api.ts";
import { userOf, waitFor, type CheckContext } from "../src/checks.ts";
import {
  ApprovalWatcher,
  contractScopes,
  deleteProject,
  forwardScope,
  newEvalId,
  newPassword,
  platformOrigin,
  provision,
  readServerFile,
  type Provisioned,
} from "../src/provision.ts";
import { Redactor, redacted } from "../src/redact.ts";
import {
  firstFailure,
  writeRedacted,
  type AttemptResult,
} from "../src/report.ts";
import type { Scenario } from "../src/scenario.ts";
import {
  makeAttemptDirs,
  prepareWork,
  resolveEnvFile,
} from "../src/workdir.ts";

const toolRoot = fileURLToPath(new URL("..", import.meta.url));
const repoRoot = join(toolRoot, "..", "..");
const root = mkdtempSync(join(tmpdir(), "skills-eval-harness-"));
const env = { PATH: process.env.PATH ?? "/usr/bin:/bin", HOME: root };

function script(name: string, body: string): string {
  const path = join(root, name);
  writeFileSync(path, `#!/usr/bin/env node\n${body}\n`);
  chmodSync(path, 0o755);
  return path;
}

function scenarioOf(extra: Partial<Scenario> = {}): Scenario {
  return {
    name: "sample",
    dir: join(root, "scenario"),
    skill: "orvano-sample",
    seed: null,
    setup: { users: [], steps: [] },
    agentAdmin: false,
    agentLogin: false,
    env: {},
    envFile: {},
    caps: { turns: 10, minutes: 5, usd: 0.5 },
    attempts: 2,
    gate: null,
    build: [],
    buildMinutes: 10,
    start: null,
    clientPaths: [],
    prompt: "Build it.",
    ...extra,
  };
}

// ---------------------------------------------------------------------------------------------------------------
// A stand in Orvano: answers each route from a table and records every request.

interface Seen {
  readonly method: string;
  readonly path: string;
  readonly headers: IncomingMessage["headers"];
  readonly body: unknown;
}

type Route = (seen: Seen) => { status: number; body?: unknown };

async function fakeServer(
  routes: Record<string, Route>,
): Promise<{ url: string; seen: Seen[]; server: Server }> {
  const seen: Seen[] = [];
  const server = createServer((req, res) => {
    let raw = "";
    req.on("data", (chunk: Buffer) => {
      raw += chunk.toString();
    });
    req.on("end", () => {
      const s: Seen = {
        method: req.method ?? "",
        path: req.url ?? "",
        headers: req.headers,
        body: raw === "" ? undefined : (JSON.parse(raw) as unknown),
      };
      seen.push(s);
      const route =
        routes[`${s.method} ${s.path}`] ??
        Object.entries(routes).find(([key]) => {
          const [method, pattern] = key.split(" ");
          return (
            method === s.method &&
            pattern?.endsWith("*") === true &&
            s.path.startsWith(pattern.slice(0, -1))
          );
        })?.[1];
      const answer = route?.(s) ?? { status: 404, body: { code: "not_found" } };
      res.writeHead(answer.status, { "Content-Type": "application/json" });
      res.end(answer.body === undefined ? "" : JSON.stringify(answer.body));
    });
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  const { port } = server.address() as AddressInfo;
  after(() => server.close());
  return { url: `http://127.0.0.1:${port}`, seen, server };
}

// ---------------------------------------------------------------------------------------------------------------
// agent.ts

test("the committed pin names a Claude Code version and a model (AC-5)", () => {
  const pin = readPin(toolRoot);
  assert.match(pin.claudeCode, /^\d+\.\d+\.\d+$/);
  assert.notEqual(pin.model, "");
});

test("a pin without a full version is refused (AC-5)", () => {
  const dir = join(root, "bad-pin");
  mkdirSync(dir);
  writeFileSync(
    join(dir, "agent.json"),
    JSON.stringify({ claude_code: "latest", model: "claude-sonnet-5-5" }),
  );
  assert.throws(() => readPin(dir), /claude_code \(x\.y\.z\)/);
});

test("claudeVersion reads the version from --version and answers null when the binary is missing (AC-5)", async () => {
  const fake = script(
    "claude-version",
    'console.log("2.1.345 (Claude Code)");',
  );
  assert.equal(await claudeVersion(fake, env, root), "2.1.345");
  assert.equal(
    await claudeVersion(join(root, "no-such-claude"), env, root),
    null,
  );
});

test("resultLine reads the last result line of the stream", () => {
  const line = resultLine([
    { type: "result", subtype: "early", num_turns: 1 },
    { type: "assistant" },
    {
      type: "result",
      subtype: "success",
      is_error: false,
      num_turns: 7,
      total_cost_usd: 0.31,
      result: "done",
    },
  ]);
  assert.deepEqual(line, {
    subtype: "success",
    isError: false,
    turns: 7,
    costUsd: 0.31,
    text: "done",
  });
  assert.equal(resultLine([{ type: "assistant" }]), null);
});

test("runAgent sends the prompt on stdin, passes the caps and redacts every event as it arrives (AC-5, AC-15)", async () => {
  const fake = script(
    "claude-stream",
    `let input = "";
process.stdin.on("data", (c) => { input += c; });
process.stdin.on("end", () => {
  const out = (e) => process.stdout.write(JSON.stringify(e) + "\\n");
  out({ type: "system", args: process.argv.slice(2) });
  out({ type: "assistant", message: { content: [{ type: "text", text: "prompt was: " + input + " key ora_" + "s3cretvalue00000000" }] } });
  process.stdout.write("not json at all\\n");
  out({ type: "result", subtype: "success", is_error: false, num_turns: 3, total_cost_usd: 0.12, result: "ok" });
});`,
  );
  const redactor = new Redactor();
  const seen: unknown[] = [];
  const outcome = await runAgent({
    claude: fake,
    model: "claude-sonnet-5-5",
    caps: { turns: 9, minutes: 1, usd: 0.4 },
    cwd: root,
    env,
    prompt: "build the notes page",
    redactor,
    onEvent: (e) => seen.push(e),
  });
  assert.equal(outcome.cap, null);
  assert.equal(outcome.turns, 3);
  assert.equal(outcome.costUsd, 0.12);
  assert.equal(outcome.costKnown, true);
  assert.equal(outcome.apiError, null);
  assert.equal(seen.length, 4);
  const args = obj(outcome.events[0]).args as string[];
  assert.deepEqual(
    args.slice(args.indexOf("--max-turns"), args.indexOf("--max-turns") + 2),
    ["--max-turns", "9"],
  );
  assert.deepEqual(
    args.slice(
      args.indexOf("--max-budget-usd"),
      args.indexOf("--max-budget-usd") + 2,
    ),
    ["--max-budget-usd", "0.40"],
  );
  const stream = JSON.stringify(outcome.events);
  assert.match(stream, /prompt was: build the notes page/);
  assert.doesNotMatch(
    stream,
    /s3cretvalue/,
    "a credential shaped value never stays in an event",
  );
  assert.ok(stream.includes(redacted));
  assert.deepEqual(outcome.events[2], {
    type: "unparsed",
    text: "not json at all",
  });
});

test("runAgent stops a run past its minutes cap and counts the cap as its cost (AC-5)", async () => {
  const fake = script(
    "claude-slow",
    `process.stdout.write(JSON.stringify({ type: "assistant" }) + "\\n");
setTimeout(() => {}, 60000);`,
  );
  const started = Date.now();
  const outcome = await runAgent({
    claude: fake,
    model: "m",
    caps: { turns: 5, minutes: 0.02, usd: 0.7 },
    cwd: root,
    env,
    prompt: "",
    redactor: new Redactor(),
  });
  assert.ok(Date.now() - started < 20_000, "the runner killed the process");
  assert.equal(outcome.cap, "minutes");
  assert.equal(outcome.costUsd, 0.7);
  assert.equal(outcome.costKnown, false);
});

test("runAgent reports an API refusal before any turn, so the attempt is retried, not failed (AC-13)", async () => {
  const fake = script(
    "claude-refused",
    `process.stdout.write(JSON.stringify({ type: "result", subtype: "error_during_execution", is_error: true, num_turns: 0, result: "overloaded" }) + "\\n");
process.exit(1);`,
  );
  const outcome = await runAgent({
    claude: fake,
    model: "m",
    caps: { turns: 5, minutes: 1, usd: 0.5 },
    cwd: root,
    env,
    prompt: "",
    redactor: new Redactor(),
  });
  assert.equal(outcome.exitCode, 1);
  assert.match(outcome.apiError ?? "", /overloaded/);
});

// ---------------------------------------------------------------------------------------------------------------
// provision.ts

test("readServerFile needs url, cli_token_eval and mailpit_url and registers every token, key and secret", () => {
  const file = join(root, "server.json");
  writeFileSync(
    file,
    JSON.stringify({
      url: "http://127.0.0.1:5000",
      cli_token_eval: "orl_evalLoginValue1",
      cli_token_site: "orl_siteLoginValue1",
      mailpit_url: "http://127.0.0.1:8025",
      server_key: "ork_serverKeyValue1",
      admin_email: "admin@example.com",
    }),
  );
  const server = readServerFile(file);
  assert.equal(server.url, "http://127.0.0.1:5000");
  assert.equal(server.cliTokenEval, "orl_evalLoginValue1");
  assert.equal(server.cliTokenSite, "orl_siteLoginValue1");
  assert.deepEqual(
    [...server.secrets].sort(),
    [
      "orl_evalLoginValue1",
      "orl_siteLoginValue1",
      "ork_serverKeyValue1",
    ].sort(),
  );

  writeFileSync(
    file,
    JSON.stringify({
      url: "http://x",
      cli_token_eval: "orl_a",
      mailpit_url: "http://m",
    }),
  );
  assert.equal(
    readServerFile(file).cliTokenSite,
    null,
    "cli_token_site is optional",
  );

  writeFileSync(
    file,
    JSON.stringify({ url: "http://x", mailpit_url: "http://m" }),
  );
  assert.throws(() => readServerFile(file), /has no "cli_token_eval"/);
});

test("the contract's scope enums hold admin for agents and the forwarding scope for keys (AC-3)", () => {
  const scopes = contractScopes(repoRoot);
  assert.ok(scopes.agent.includes("admin"));
  assert.ok(scopes.key.includes(forwardScope));
});

test("eval IDs are 6 lowercase base32 characters and passwords are 24 characters", () => {
  for (let i = 0; i < 50; i++) {
    assert.match(newEvalId(), /^[a-z2-7]{6}$/);
    assert.equal(newPassword().length, 24);
  }
  assert.notEqual(newPassword(), newPassword());
});

function provisionRoutes(): Record<string, Route> {
  let users = 0;
  return {
    "POST /v1/projects": () => ({ status: 201, body: { id: "prj_eval1" } }),
    "POST /v1/platforms": () => ({ status: 201, body: {} }),
    "POST /v1/api_keys": () => ({
      status: 201,
      body: { id: "key_1", secret: "ork_provisionedServerKey" },
    }),
    "POST /v1/auth/password/sign_up": () => {
      users++;
      return {
        status: 201,
        body: {
          user: { id: `usr_${users}` },
          access_token: `eyJaccessToken${users}xxxx`,
        },
      };
    },
    "POST /v1/db/default/migrations": () => ({
      status: 201,
      body: { id: "mig_1", confirm: ["drop notes.old"] },
    }),
    "POST /v1/db/default/migrations/mig_1/apply": () => ({
      status: 200,
      body: {},
    }),
    "POST /v1/db/default/notes": () => ({ status: 201, body: {} }),
    "POST /v1/storage/buckets": () => ({ status: 201, body: {} }),
    "POST /v1/agent_tokens": () => ({
      status: 201,
      body: { token: "ora_provisionedAgentToken" },
    }),
  };
}

const scopes = {
  agent: ["admin", "db.read", "db.write"],
  key: ["db.read", forwardScope, "api_key.create"],
};

test("provision makes a fresh project with a key, users, setup and an agent token without admin (AC-3)", async () => {
  const { url, seen } = await fakeServer(provisionRoutes());
  const redactor = new Redactor();
  const scenario = scenarioOf({
    setup: {
      users: ["a"],
      steps: [
        { migrate: [{ type: "create_table", table: "notes" }] },
        { rows: { table: "notes", as: "a", values: [{ title: "one" }] } },
        { rows: { table: "notes", as: "server", values: [{ title: "two" }] } },
        { bucket: { name: "avatars" } },
      ],
    },
  });
  const p = await provision(
    {
      url,
      cliTokenEval: "orl_memberLogin0001",
      cliTokenSite: null,
      mailpitUrl: "",
      secrets: [],
    },
    scenario,
    2,
    scopes,
    redactor,
  );

  assert.equal(p.project, "prj_eval1");
  assert.match(p.projectName, /^eval-sample-2-[a-z2-7]{6}$/);
  assert.equal(p.users.a?.email, `a.${p.evalId}@example.com`);
  const byPath = (path: string) => seen.filter((s) => s.path === path);

  const project = byPath("/v1/projects")[0];
  assert.equal(project?.headers.authorization, "Bearer orl_memberLogin0001");
  assert.ok(
    project.headers["idempotency-key"],
    "every change carries an Idempotency-Key",
  );
  assert.deepEqual(byPath("/v1/platforms")[0]?.body, {
    type: "web",
    name: "Skills eval",
    identifier: platformOrigin,
  });
  assert.equal(
    byPath("/v1/platforms")[0]?.headers["orvano-project"],
    "prj_eval1",
  );
  assert.deepEqual(
    obj(byPath("/v1/api_keys")[0]?.body).scopes,
    ["db.read", "api_key.create"],
    "the server key holds every scope but the forwarding one",
  );
  assert.deepEqual(byPath("/v1/db/default/migrations/mig_1/apply")[0]?.body, {
    confirm: ["drop notes.old"],
  });
  const rows = byPath("/v1/db/default/notes");
  assert.equal(
    rows[0]?.headers.authorization,
    "Bearer eyJaccessToken1xxxx",
    "a user's row is made with that user's token",
  );
  assert.equal(
    rows[1]?.headers.authorization,
    "Bearer ork_provisionedServerKey",
  );
  assert.equal(byPath("/v1/storage/buckets").length, 1);
  const token = obj(byPath("/v1/agent_tokens")[0]?.body);
  assert.deepEqual(
    token.scopes,
    ["db.read", "db.write"],
    "no admin without agent_admin",
  );
  assert.equal(token.expires_in_seconds, 7200);

  const registered = [
    "ork_provisionedServerKey",
    "ora_provisionedAgentToken",
    "eyJaccessToken1xxxx",
    p.users.a.password,
  ];
  for (const secret of registered) {
    assert.equal(
      redactor.redact(`x ${secret} x`),
      `x ${redacted} x`,
      "every credential is registered for redaction",
    );
  }
});

test("provision gives the agent admin only when the scenario sets agent_admin (AC-3)", async () => {
  const { url, seen } = await fakeServer(provisionRoutes());
  await provision(
    {
      url,
      cliTokenEval: "orl_memberLogin0001",
      cliTokenSite: null,
      mailpitUrl: "",
      secrets: [],
    },
    scenarioOf({ agentAdmin: true }),
    1,
    scopes,
    new Redactor(),
  );
  const token = seen.find((s) => s.path === "/v1/agent_tokens");
  assert.deepEqual(obj(token?.body).scopes, ["admin", "db.read", "db.write"]);
});

test("provision stops with the call and its answer when a setup step is refused", async () => {
  const routes = provisionRoutes();
  routes["POST /v1/storage/buckets"] = () => ({
    status: 422,
    body: { code: "validation_failed" },
  });
  const { url } = await fakeServer(routes);
  await assert.rejects(
    provision(
      {
        url,
        cliTokenEval: "orl_memberLogin0001",
        cliTokenSite: null,
        mailpitUrl: "",
        secrets: [],
      },
      scenarioOf({ setup: { users: [], steps: [{ bucket: { name: "x" } }] } }),
      1,
      scopes,
      new Redactor(),
    ),
    (error: unknown) =>
      error instanceof ApiError &&
      /POST \/v1\/storage\/buckets answered 422/.test(error.message),
  );
});

test("the approval watcher approves each pending approval once and records how it ended (AC-7)", async () => {
  let pending = [
    { id: "apr_1", kind: "migration" },
    { id: "apr_2", kind: "bucket_delete" },
  ];
  const { url, seen } = await fakeServer({
    "GET /v1/approvals?status=pending&limit=100": () => ({
      status: 200,
      body: { data: pending },
    }),
    "POST /v1/approvals/apr_1/approve": () => {
      pending = pending.filter((a) => a.id !== "apr_1");
      return { status: 200, body: { status: "approved" } };
    },
    "POST /v1/approvals/apr_2/approve": () => ({
      status: 409,
      body: { status: "voided", code: "approval.voided" },
    }),
  });
  const watcher = new ApprovalWatcher(new Api(url, "orl_member", "prj_1"), 10);
  watcher.start();
  await waitFor(
    () =>
      Promise.resolve(
        seen.filter((s) => s.path.endsWith("/approve")).length >= 3,
      ),
    5_000,
    10,
  );
  const records = await watcher.stop();
  const approvals = seen.filter((s) => s.path.endsWith("/approve"));
  assert.equal(
    approvals.filter((s) => s.path.includes("apr_1")).length,
    1,
    "an approved one is never sent again",
  );
  assert.equal(approvals[0]?.headers["orvano-project"], "prj_1");
  const apr1 = records.find((r) => r.id === "apr_1");
  assert.equal(apr1?.status, "approved");
  assert.equal(apr1.kind, "migration");
  assert.ok(apr1.approved_at !== null);
  const apr2 = records.find((r) => r.id === "apr_2");
  assert.equal(apr2?.status, "voided");
  assert.equal(apr2.approved_at, null);
});

test("the approval watcher keeps going when the server is unreachable", async () => {
  const watcher = new ApprovalWatcher(
    new Api("http://127.0.0.1:9", "orl_member", "prj_1"),
    10_000,
  );
  await watcher.poll();
  assert.deepEqual(await watcher.stop(), []);
});

test("a failed project delete is reported, never thrown", async () => {
  const { url } = await fakeServer({
    "DELETE /v1/projects/prj_1": () => ({ status: 500, body: {} }),
    "DELETE /v1/projects/prj_2": () => ({ status: 204 }),
  });
  const manage = new Api(url, "orl_member", null);
  assert.equal(
    await deleteProject(manage, "prj_1"),
    "project delete answered 500",
  );
  assert.equal(await deleteProject(manage, "prj_2"), null);
  assert.match(
    (await deleteProject(new Api("http://127.0.0.1:9", null, null), "prj_3")) ??
      "",
    /^project delete failed/,
  );
});

// ---------------------------------------------------------------------------------------------------------------
// api.ts

test("the client sends its credential and project, and an Idempotency-Key only on changes", async () => {
  const { url, seen } = await fakeServer({
    "GET /v1/thing": () => ({ status: 200, body: { data: [{ id: 1 }, "x"] } }),
    "POST /v1/thing": () => ({ status: 201, body: { id: "t_1" } }),
  });
  const api = new Api(`${url}/`, "ork_key", "prj_9");
  const list = await api.get("/v1/thing");
  assert.deepEqual(data(list), [{ id: 1 }, {}]);
  const made = await api.post("/v1/thing", { a: 1 });
  assert.equal(str(made, "id"), "t_1");
  assert.equal(seen[0]?.headers["idempotency-key"], undefined);
  assert.ok(seen[1]?.headers["idempotency-key"]);
  assert.notEqual(seen[1].headers["idempotency-key"], undefined);
  assert.equal(seen[1].headers.authorization, "Bearer ork_key");
  assert.equal(seen[1].headers["orvano-project"], "prj_9");

  await api.as(null).get("/v1/thing");
  assert.equal(
    seen[2]?.headers.authorization,
    undefined,
    "as(null) is a guest",
  );
  await api.in("prj_other").get("/v1/thing");
  assert.equal(seen[3]?.headers["orvano-project"], "prj_other");
});

test("an unexpected status throws ApiError with the answer, never the credential", async () => {
  const { url } = await fakeServer({
    "GET /v1/missing": () => ({ status: 404, body: { code: "not_found" } }),
  });
  await assert.rejects(
    new Api(url, "ork_secretCredential", null).get("/v1/missing"),
    (error: unknown) =>
      error instanceof ApiError &&
      error.answer.status === 404 &&
      error.message.includes("GET /v1/missing answered 404") &&
      !error.message.includes("ork_secretCredential"),
  );
});

test("the JSON helpers answer empty values for shapes they do not expect", () => {
  assert.deepEqual(obj([1]), {});
  assert.deepEqual(obj(null), {});
  assert.equal(jsonField('{"a": 2}', "a"), 2);
  assert.equal(jsonField("not json", "a"), undefined);
  assert.equal(jsonField("[1]", "a"), undefined);
  assert.throws(
    () => str({ status: 200, body: { id: 3 }, text: '{"id":3}' }, "id"),
    /no string "id"/,
  );
});

// ---------------------------------------------------------------------------------------------------------------
// workdir.ts

function provisioned(extra: Partial<Provisioned> = {}): Provisioned {
  return {
    project: "prj_w",
    projectName: "eval-sample-1-abcdef",
    evalId: "abcdef",
    agentToken: "ora_workAgentToken",
    serverKey: "ork_workServerKey",
    users: {
      a: {
        name: "a",
        email: "a.abcdef@example.com",
        password: "Ev1-passwordpassword",
        id: "usr_a",
        accessToken: "eyJa",
      },
    },
    manage: new Api("http://127.0.0.1:9", null, null),
    ...extra,
  };
}

test("makeAttemptDirs makes the work, home, tmp, bin and config folders under one attempt folder (AC-4, AC-6)", () => {
  const dirs = makeAttemptDirs(
    join(root, "attempts"),
    "quickstart",
    2,
    "abcdef",
  );
  assert.equal(dirs.root, join(root, "attempts", "quickstart-2-abcdef"));
  for (const dir of [dirs.work, dirs.home, dirs.tmp, dirs.bin, dirs.config]) {
    assert.ok(dir.startsWith(dirs.root));
    assert.ok(existsSync(dir));
  }
});

test("resolveEnvFile turns every reference into its value (AC-4)", () => {
  const scenario = scenarioOf({
    envFile: {
      ORVANO_URL: "url",
      ORVANO_PROJECT: "project",
      ORVANO_SERVER_KEY: "server_key",
      EVAL_ID: "eval_id",
      EVAL_EMAIL: "user:a:email",
      EVAL_PASSWORD: "user:a:password",
    },
  });
  assert.deepEqual(resolveEnvFile(scenario, provisioned(), "http://srv"), {
    ORVANO_URL: "http://srv",
    ORVANO_PROJECT: "prj_w",
    ORVANO_SERVER_KEY: "ork_workServerKey",
    EVAL_ID: "abcdef",
    EVAL_EMAIL: "a.abcdef@example.com",
    EVAL_PASSWORD: "Ev1-passwordpassword",
  });
  assert.throws(
    () =>
      resolveEnvFile(
        scenarioOf({ envFile: { X: "user:b:email" } }),
        provisioned(),
        "http://srv",
      ),
    /names user b, who was not made/,
  );
});

function workFixture(name: string): { scenario: Scenario; seed: string } {
  const dir = join(root, name);
  const seed = join(dir, "seed");
  mkdirSync(join(seed, "node_modules", "junk"), { recursive: true });
  writeFileSync(join(seed, "package.json"), '{"name":"app"}\n');
  writeFileSync(join(seed, "node_modules", "junk", "x.js"), "");
  mkdirSync(join(dir, "solution"), { recursive: true });
  writeFileSync(join(dir, "solution", "page.tsx"), "export {}\n");
  writeFileSync(
    join(dir, "solution", "apply.sh"),
    'echo "applied with $ORVANO_PROJECT" > applied.txt\n',
  );
  return { scenario: scenarioOf({ dir, seed }), seed };
}

const fakeCli = () =>
  script(
    "orvano-fake",
    `const fs = require("node:fs");
const dir = process.argv[process.argv.indexOf("--dir") + 1];
fs.mkdirSync(dir + "/.claude/skills/orvano-sample", { recursive: true });
fs.writeFileSync(dir + "/.claude/skills/orvano-sample/SKILL.md", "skill");`,
  );

const sdk = {
  tsTarball: "/sdk/orvano.tgz",
  dartOrvano: "/sdk/dart",
  dartFlutter: "/sdk/flutter",
};

test("prepareWork lays out the seed, skills, MCP config, .env.local and SDK pin, without build output (AC-4)", async () => {
  const { scenario } = workFixture("work-agent");
  const dirs = makeAttemptDirs(
    join(root, "attempts"),
    "work-agent",
    1,
    "abcdef",
  );
  const cli = fakeCli();
  await prepareWork({
    scenario,
    dirs,
    provisioned: provisioned(),
    url: "http://srv",
    cli,
    sdk,
    golden: false,
    isolate: false,
    noSkills: false,
    env,
    envFile: { ORVANO_PROJECT: "prj_w", EVAL_EMAIL: "a.abcdef@example.com" },
  });
  const work = dirs.work;
  assert.ok(existsSync(join(work, "package.json")));
  assert.ok(
    !existsSync(join(work, "node_modules")),
    "build output is never copied",
  );
  assert.ok(existsSync(join(work, ".git")));
  assert.ok(existsSync(join(work, ".claude/skills/orvano-sample/SKILL.md")));
  assert.ok(lstatSync(join(dirs.bin, "orvano")).isSymbolicLink());
  assert.equal(readlinkSync(join(dirs.bin, "orvano")), cli);
  assert.deepEqual(JSON.parse(readFileSync(join(work, ".mcp.json"), "utf8")), {
    mcpServers: {
      orvano: {
        type: "http",
        url: "http://srv/mcp",
        headers: { Authorization: "Bearer ora_workAgentToken" },
      },
    },
  });
  assert.equal(
    readFileSync(join(work, ".env.local"), "utf8"),
    "ORVANO_PROJECT=prj_w\nEVAL_EMAIL=a.abcdef@example.com\n",
  );
  assert.match(
    readFileSync(join(work, "pnpm-workspace.yaml"), "utf8"),
    /orvano: "file:\/sdk\/orvano\.tgz"/,
  );
  assert.ok(
    !existsSync(join(work, "page.tsx")),
    "an agent run gets no solution",
  );
});

test("prepareWork for the golden solution copies it without apply.sh, then runs apply.sh in the work folder (AC-12)", async () => {
  const { scenario } = workFixture("work-golden");
  const dirs = makeAttemptDirs(
    join(root, "attempts"),
    "work-golden",
    1,
    "abcdef",
  );
  await prepareWork({
    scenario,
    dirs,
    provisioned: provisioned(),
    url: "http://srv",
    cli: fakeCli(),
    sdk,
    golden: true,
    isolate: false,
    noSkills: false,
    env: { ...env, ORVANO_PROJECT: "prj_w" },
    envFile: {},
  });
  assert.ok(existsSync(join(dirs.work, "page.tsx")));
  assert.ok(!existsSync(join(dirs.work, "apply.sh")));
  assert.ok(
    !existsSync(join(dirs.work, ".env.local")),
    "no env_file, no .env.local",
  );
  assert.equal(
    readFileSync(join(dirs.work, "applied.txt"), "utf8"),
    "applied with prj_w\n",
  );
});

test("prepareWork stops when the skills install fails", async () => {
  const { scenario } = workFixture("work-fail");
  const dirs = makeAttemptDirs(
    join(root, "attempts"),
    "work-fail",
    1,
    "abcdef",
  );
  await assert.rejects(
    prepareWork({
      scenario,
      dirs,
      provisioned: provisioned(),
      url: "http://srv",
      cli: script(
        "orvano-broken",
        'console.error("no pack"); process.exit(4);',
      ),
      sdk,
      golden: false,
      isolate: false,
      noSkills: false,
      env,
      envFile: {},
    }),
    /orvano skills install exited 4/,
  );
});

// ---------------------------------------------------------------------------------------------------------------
// report.ts and checks.ts

test("firstFailure names the first failed step, else the note or reason", () => {
  const base: AttemptResult = {
    n: 1,
    status: "failed",
    reason: "check_failed",
    cap: null,
    turns: 0,
    cost_usd: 0,
    cost_known: true,
    duration_s: 0,
    approvals: [],
    skills_used: [],
    mcp_tools: {},
    app_digest: null,
    steps: [
      { name: "build", status: "passed", detail: "ok" },
      { name: "list_shows", status: "failed", detail: "no list" },
      { name: "later", status: "failed", detail: "x" },
    ],
    note: null,
  };
  assert.equal(firstFailure(base), "list_shows: no list");
  assert.equal(
    firstFailure({ ...base, steps: [], note: "setup broke" }),
    "setup broke",
  );
  assert.equal(firstFailure({ ...base, steps: [] }), "check_failed");
});

test("writeRedacted makes the folder and never writes a registered value (AC-15)", () => {
  const redactor = new Redactor();
  redactor.register("plainSecretValue");
  const path = join(root, "out", "deep", "setup.log");
  writeRedacted(path, "token plainSecretValue end", redactor);
  assert.equal(readFileSync(path, "utf8"), `token ${redacted} end`);
});

test("userOf answers a setup user and names a missing one", () => {
  const t = {
    users: {
      a: {
        email: "a@x",
        password: "p",
        id: "usr_a",
        as: () => Promise.reject(new Error()),
      },
    },
  } as unknown as CheckContext;
  assert.equal(userOf(t, "a").id, "usr_a");
  assert.throws(() => userOf(t, "b"), /has no user b/);
});

test("waitFor answers true once the probe holds, false at the timeout, and lets a failing probe's error through", async () => {
  let n = 0;
  assert.equal(await waitFor(() => Promise.resolve(++n >= 3), 2_000, 5), true);
  assert.equal(n, 3);
  assert.equal(await waitFor(() => Promise.resolve(false), 50, 10), false);
  await assert.rejects(
    waitFor(() => Promise.reject(new Error("down")), 50, 10),
    /down/,
  );
});
