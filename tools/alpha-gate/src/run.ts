// The gate run (spec 0040, AC-4 to AC-11): every step a private alpha tester takes, in order, against one fresh server.

import { randomBytes } from "node:crypto";
import {
  chmodSync,
  existsSync,
  mkdirSync,
  readFileSync,
  writeFileSync,
} from "node:fs";
import { createServer } from "node:net";
import { join, resolve } from "node:path";

import { AdminApi, field } from "./api.ts";
import {
  copySample,
  migrationNotApplied,
  notesMigrationFile,
  prepareCopy,
  sameTypes,
  sourceExports,
} from "./app.ts";
import { Cli, downloadCli } from "./cli.ts";
import { run, runOk, runOkWhenListed } from "./exec.ts";
import { copyFlutterApp, flutterVersion, lockedVersion } from "./flutter.ts";
import { Mcp, renderCalls } from "./mcp.ts";
import type { FlutterSource, SdkSource } from "./options.ts";
import { Report, StepFailure, StepLeftOut } from "./report.ts";

export const repoRoot = resolve(import.meta.dirname, "../../..");

export interface RunInput {
  readonly url: string;
  readonly version: string;
  readonly setupToken: string;
  readonly cli: string | undefined;
  readonly sdk: SdkSource;
  readonly flutter: FlutterSource;
  /** Fail, rather than leave the Flutter step out, when this machine has no Flutter. */
  readonly requireFlutter: boolean;
  readonly digests: string | undefined;
  readonly out: string;
}

/** What the run keeps for later commands (`gate.ts token`): never printed, mode 600. */
export interface Secrets {
  url: string;
  admin_email: string;
  admin_password: string;
  session_cookie?: string;
  csrf_token?: string;
  project?: string;
  cli_token?: string;
  flutter_email?: string;
  flutter_password?: string;
}

export const adminEmail = "gate-admin@gate.example.com";
export const agentColumn = "priority";

const steps = [
  ["preflight", "The server is fresh and healthy (AC-5)"],
  ["claim", "Claim the instance as its first admin (AC-6)"],
  ["project", "Create the project todo and its web platform (AC-6)"],
  [
    "copy",
    "Copy the todo app out of the repo onto the published package (AC-9)",
  ],
  ["cli", "Get the released CLI, sign it in and link the app (AC-7)"],
  ["migrate", "Apply the notes migration file with the CLI (AC-8)"],
  ["types", "Generate typed models and compare with the committed ones (AC-8)"],
  ["install", "Install the app with npm, outside any workspace (AC-9)"],
  ["app", "Run the app's @gate tests against the server (AC-9)"],
  ["mcp", "An agent adds a column through MCP (AC-10)"],
  [
    "types_after",
    "The new column reaches the types and the app still builds (AC-11)",
  ],
  ["app_after", "The typed notes test passes on the changed table (AC-11)"],
  [
    "flutter",
    "A Flutter app signs up, writes a row, reads it and signs out (spec 0102)",
  ],
] as const;

type StepName = (typeof steps)[number][0];

function title(name: StepName): string {
  return steps.find(([n]) => n === name)?.[1] ?? name;
}

function password(): string {
  return randomBytes(24).toString("base64url");
}

export function writeSecrets(out: string, secrets: Secrets): void {
  const path = join(out, "secrets.json");
  writeFileSync(path, `${JSON.stringify(secrets, null, 2)}\n`, {
    mode: 0o600,
  });
  // The mode above applies only when the file is new; a rewrite keeps the old one, so set it every time.
  chmodSync(path, 0o600);
}

export function readSecrets(out: string): Secrets {
  const path = join(out, "secrets.json");
  if (!existsSync(path)) {
    throw new StepFailure(
      `No secrets.json in ${out}; pass the --out folder of a gate run.`,
    );
  }
  return JSON.parse(readFileSync(path, "utf8")) as Secrets;
}

function portFree(port: number): Promise<boolean> {
  return new Promise((done) => {
    const server = createServer();
    server.once("error", () => {
      done(false);
    });
    server.listen(port, "127.0.0.1", () => {
      server.close(() => {
        done(true);
      });
    });
  });
}

interface PlaywrightSummary {
  expected: number;
  unexpected: number;
  skipped: number;
  flaky: number;
}

async function playwright(
  dir: string,
  out: string,
  grep: string,
  label: string,
): Promise<PlaywrightSummary> {
  if (!(await portFree(3100))) {
    throw new StepFailure(
      "Port 3100 is taken; the app's test server needs it. Stop what runs there.",
    );
  }
  const jsonFile = join(out, `playwright-${label}.json`);
  const ran = await run(
    "npx",
    [
      "playwright",
      "test",
      "--grep",
      grep,
      "--workers=2",
      "--reporter=list,json",
    ],
    {
      cwd: dir,
      env: {
        ORVANO_TEST_SERVER: join(out, "server.json"),
        PLAYWRIGHT_JSON_OUTPUT_NAME: jsonFile,
        CI: undefined,
        FORCE_COLOR: "0",
      },
      stream: true,
      timeoutMs: 20 * 60_000,
    },
  );
  writeFileSync(join(out, `playwright-${label}.log`), ran.stdout + ran.stderr);
  if (!existsSync(jsonFile)) {
    throw new StepFailure(
      `Playwright wrote no report (exit ${ran.code}):\n${ran.stderr || ran.stdout}`,
    );
  }
  const report = JSON.parse(readFileSync(jsonFile, "utf8")) as {
    stats: PlaywrightSummary;
  };
  if (ran.code !== 0 || report.stats.unexpected > 0) {
    throw new StepFailure(
      `Playwright exited ${ran.code} with ${report.stats.unexpected} failed tests; see playwright-${label}.log.\n${ran.stdout.slice(-3000)}`,
    );
  }
  return report.stats;
}

export async function gateRun(
  input: RunInput,
  report: Report,
): Promise<string> {
  const api = new AdminApi(input.url);
  const secrets: Secrets = {
    url: input.url,
    admin_email: adminEmail,
    admin_password: password(),
  };
  report.secret(secrets.admin_password);
  report.secret(input.setupToken);
  writeSecrets(input.out, secrets);
  const appDir = join(input.out, "todo");
  let cli: Cli | undefined;
  let mcpTranscript = "";

  const step = (
    name: StepName,
    body: (note: (line: string) => void) => Promise<void>,
  ) => report.step(name, title(name), body);

  try {
    await step("preflight", async (note) => {
      await api.expect(200, "GET", "/healthz");
      await api.expect(200, "GET", "/readyz");
      const setup = await api.expect(200, "GET", "/v1/setup");
      const claimed = (setup.body as { claimed?: unknown } | undefined)
        ?.claimed;
      if (claimed !== false) {
        throw new StepFailure(
          `This server is not fresh: GET /v1/setup answered ${setup.text}. Reset it with server-up.sh --reset.`,
        );
      }
      note(
        '`/healthz` and `/readyz` answered 200; `GET /v1/setup` answered `{"claimed":false}`.',
      );
    });

    await step("claim", async (note) => {
      const claimed = await api.expect(201, "POST", "/v1/setup/claim", {
        setup_token: input.setupToken,
        email: adminEmail,
        name: "Alpha gate",
        password: secrets.admin_password,
        organization_name: "Alpha gate",
      });
      await api.adoptSession(claimed, "POST /v1/setup/claim");
      const session = api.session;
      if (session !== undefined) {
        secrets.session_cookie = session.cookie;
        secrets.csrf_token = session.csrf;
        report.secret(session.cookie);
        report.secret(session.csrf);
      }
      writeSecrets(input.out, secrets);
      note(
        `Claimed as ${adminEmail}; the session reads access \`member\`, role \`admin\`.`,
      );
    });

    await step("project", async (note) => {
      const project = await api.expect(201, "POST", "/v1/projects", {
        name: "todo",
      });
      api.project = field(project, "id", "POST /v1/projects");
      secrets.project = api.project;
      writeSecrets(input.out, secrets);
      await api.expect(
        201,
        "POST",
        "/v1/platforms",
        { type: "web", name: "Todo app", identifier: "http://app.localhost" },
        { project: true },
      );
      note(
        `Project \`${api.project}\` with a web platform for \`http://app.localhost\`.`,
      );
    });

    await step("copy", async (note) => {
      const count = await copySample(repoRoot, appDir);
      prepareCopy(appDir, input.sdk);
      note(
        `Copied ${count} files of \`examples/next\` to \`${appDir}\`; \`orvano\` is ${input.sdk.kind === "version" ? `\`${input.sdk.version}\` from npm` : `the packed file \`${input.sdk.path}\``}.`,
      );
    });

    await step("cli", async (note) => {
      const binary =
        input.cli ?? (await downloadCli(input.version, join(input.out, "cli")));
      cli = new Cli(resolve(binary), input.url, join(input.out, "cli-config"));
      const version = (await cli.version()).stdout.trim();
      if (
        version !== input.version &&
        !version.startsWith(`${input.version}+`)
      ) {
        throw new StepFailure(
          `orvano --version printed "${version}", expected ${input.version}.`,
        );
      }
      note(
        `\`orvano --version\` printed \`${version}\` (${input.cli === undefined ? "downloaded from the GitHub Release and checked against SHA256SUMS" : `--cli ${input.cli}`}).`,
      );

      const started = await api.expect(200, "POST", "/v1/account/cli_logins", {
        client_name: "Alpha gate",
      });
      const userCode = field(
        started,
        "user_code",
        "POST /v1/account/cli_logins",
      );
      const deviceCode = field(
        started,
        "device_code",
        "POST /v1/account/cli_logins",
      );
      report.secret(deviceCode);
      await api.expect(
        200,
        "POST",
        `/v1/account/cli_logins/${userCode}/approve`,
      );
      const exchanged = await api.expect(
        200,
        "POST",
        "/v1/account/cli_logins/exchange",
        { device_code: deviceCode },
      );
      const token = field(
        exchanged,
        "token",
        "POST /v1/account/cli_logins/exchange",
      );
      report.secret(token);
      secrets.cli_token = token;
      writeSecrets(input.out, secrets);
      await cli.ok(["login", "--token", "-"], appDir, token);
      const who = await cli.ok(["whoami"], appDir);
      note(
        `\`orvano login --token -\` signed in: ${who.stdout.trim().split("\n")[0] ?? ""}`,
      );
      await cli.ok(["link", "--project", api.project ?? ""], appDir);
      if (!existsSync(join(appDir, ".orvano", "link.json"))) {
        throw new StepFailure("orvano link wrote no .orvano/link.json.");
      }
      note("`orvano link` wrote `.orvano/link.json` in the app folder.");
    });

    await step("migrate", async (note) => {
      const c = cli as Cli;
      const up = await c.ok(["db", "migrate", "up", "--yes"], appDir);
      note(
        `\`orvano db migrate up --yes\`: ${up.stdout.trim().replace(/\s+/g, " ")}`,
      );
      const status = await c.ok(["db", "migrate", "status", "--json"], appDir);
      const problem = migrationNotApplied(status.stdout, notesMigrationFile);
      if (problem) {
        throw new StepFailure(
          `orvano db migrate status --json: ${problem}\n${status.stdout}`,
        );
      }
      note(
        `\`orvano db migrate status --json\` lists \`${notesMigrationFile}\` as applied, with nothing pending.`,
      );
    });

    await step("types", async (note) => {
      const c = cli as Cli;
      await c.ok(["types", "--lang", "ts", "--out", "orvano-types.ts"], appDir);
      const fresh = readFileSync(join(appDir, "orvano-types.ts"), "utf8");
      const committed = readFileSync(
        join(repoRoot, "examples/next/orvano-types.ts"),
        "utf8",
      );
      if (!sameTypes(fresh, committed)) {
        writeFileSync(join(input.out, "orvano-types.fresh.ts"), fresh);
        throw new StepFailure(
          "orvano types from the fresh server differs from examples/next/orvano-types.ts after line 1; see orvano-types.fresh.ts.",
        );
      }
      note(
        `\`orvano types --lang ts\` matches the committed \`orvano-types.ts\` after its first line (${fresh.split("\n")[0] ?? ""}).`,
      );
    });

    await step("install", async (note) => {
      // A version published minutes ago may not be in npm's listing yet (spec 0102, AC-14).
      await (input.sdk.kind === "version" ? runOkWhenListed : runOk)(
        "npm",
        ["install", "--no-audit", "--no-fund", "--prefer-online"],
        { cwd: appDir, timeoutMs: 15 * 60_000 },
      );
      const installed = JSON.parse(
        readFileSync(join(appDir, "node_modules/orvano/package.json"), "utf8"),
      ) as { version: string; exports?: unknown };
      const sources = sourceExports(installed.exports);
      if (sources.length > 0) {
        throw new StepFailure(
          `The installed orvano package exports TypeScript sources: ${sources.join(", ")}`,
        );
      }
      await runOk("npx", ["playwright", "install", "chromium"], {
        cwd: appDir,
        timeoutMs: 15 * 60_000,
      });
      note(
        `\`npm install\` installed \`orvano@${installed.version}\` (compiled exports); Chromium is installed.`,
      );
    });

    await step("app", async (note) => {
      writeFileSync(
        join(input.out, "server.json"),
        `${JSON.stringify({ url: input.url, project: api.project }, null, 2)}\n`,
      );
      const stats = await playwright(appDir, input.out, "@gate", "gate");
      if (stats.skipped > 0 || stats.expected !== 6) {
        throw new StepFailure(
          `Expected 6 @gate tests to pass with none skipped; got ${stats.expected} passed, ${stats.skipped} skipped.`,
        );
      }
      note(
        `${stats.expected} \`@gate\` tests passed (${stats.flaky} flaky, ${stats.skipped} skipped), with the bundle's limits on.`,
      );
    });

    await step("mcp", async (note) => {
      const issued = await api.expect(
        201,
        "POST",
        "/v1/agent_tokens",
        {
          name: "gate-agent",
          scopes: ["database.read", "database.write"],
          expires_in_seconds: 3600,
        },
        { project: true },
      );
      const token = field(issued, "token", "POST /v1/agent_tokens");
      const tokenId = field(issued, "id", "POST /v1/agent_tokens");
      report.secret(token);
      const mcp = await Mcp.connect(input.url, token);
      try {
        if (mcp.serverName !== "orvano") {
          throw new StepFailure(
            `MCP initialize answered the server "${mcp.serverName}", expected orvano.`,
          );
        }
        const names = (await mcp.tools()).map((t) => t.name);
        for (const needed of [
          "plan_migration",
          "apply_migration",
          "describe_schema",
          "get_project_overview",
        ]) {
          if (!names.includes(needed)) {
            throw new StepFailure(
              `tools/list has no ${needed}: ${names.join(", ")}`,
            );
          }
        }
        note(
          `\`initialize\` answered \`orvano\`; \`tools/list\` gave ${names.length} tools: ${names.join(", ")}.`,
        );
        const overview = await mcp.ok("get_project_overview");
        if (!JSON.stringify(overview).includes('"notes"')) {
          throw new StepFailure(
            `get_project_overview does not show the table notes: ${JSON.stringify(overview)}`,
          );
        }
        const operations = [
          {
            type: "add_column",
            table: "notes",
            column: agentColumn,
            column_type: "enum",
            values: ["low", "normal", "high"],
            default: "normal",
          },
        ];
        const dry = await mcp.ok("plan_migration", {
          database: "default",
          description: "add_priority",
          operations,
          dry_run: true,
        });
        if (dry.dry_run !== true) {
          throw new StepFailure(
            `The dry run plan answered no dry run envelope: ${JSON.stringify(dry)}`,
          );
        }
        const plan = await mcp.ok("plan_migration", {
          database: "default",
          description: "add_priority",
          operations,
        });
        const migrationId = plan.id;
        if (
          typeof migrationId !== "string" ||
          !migrationId.startsWith("mig_") ||
          plan.destructive !== false
        ) {
          throw new StepFailure(
            `plan_migration answered no non destructive mig_ plan: ${JSON.stringify(plan)}`,
          );
        }
        await mcp.ok("apply_migration", {
          database: "default",
          migration_id: migrationId,
        });
        const schema = await mcp.ok("describe_schema", { database: "default" });
        if (!JSON.stringify(schema).includes(`"${agentColumn}"`)) {
          throw new StepFailure(
            `describe_schema does not list ${agentColumn}: ${JSON.stringify(schema)}`,
          );
        }
        note(
          `The agent planned (\`dry_run\` first, then \`${migrationId}\`, not destructive), applied it, and \`describe_schema\` lists \`notes.${agentColumn}\`.`,
        );
      } finally {
        mcpTranscript = renderCalls(mcp.calls);
        await mcp.close();
      }
      const audit = await api.expect(
        200,
        "GET",
        `/v1/audit_events?action=migration.applied&actor_type=agent&actor_id=${tokenId}`,
      );
      const events =
        (audit.body as { data?: { actor?: { name?: string } }[] } | undefined)
          ?.data ?? [];
      if (events.length !== 1 || events[0]?.actor?.name !== "gate-agent") {
        throw new StepFailure(
          `The audit log does not hold one migration.applied by gate-agent: ${audit.text}`,
        );
      }
      note(
        "The audit log holds one `migration.applied` with actor `agent` `gate-agent`.",
      );
      await api.expect(
        204,
        "DELETE",
        `/v1/agent_tokens/${tokenId}`,
        undefined,
        { project: true },
      );
      note("The agent token was revoked (204).");
    });

    await step("types_after", async (note) => {
      const c = cli as Cli;
      await c.ok(["types", "--lang", "ts", "--out", "orvano-types.ts"], appDir);
      const types = readFileSync(join(appDir, "orvano-types.ts"), "utf8");
      const line = types
        .split("\n")
        .find((l) => l.trim().startsWith(`${agentColumn}:`));
      if (
        line?.trim() !== `${agentColumn}: "low" | "normal" | "high" | null;`
      ) {
        throw new StepFailure(
          `The row type of notes has no ${agentColumn}: "low" | "normal" | "high" | null; line:\n${types}`,
        );
      }
      await runOk("npm", ["run", "typecheck"], { cwd: appDir });
      note(
        `\`orvano types\` now writes \`${line.trim()}\`; \`npm run typecheck\` passes.`,
      );
    });

    await step("app_after", async (note) => {
      const stats = await playwright(
        appDir,
        input.out,
        "typed notes page",
        "after",
      );
      if (stats.expected !== 1) {
        throw new StepFailure(
          `Expected the typed notes test to pass once; ${stats.expected} passed.`,
        );
      }
      note(
        "`npm run build` passed with the new types, and the typed notes test passed on the changed table.",
      );
    });

    await step("flutter", async (note) => {
      const flutter = await flutterVersion();
      if (flutter === undefined) {
        const why = "this machine has no `flutter` command.";
        throw input.requireFlutter
          ? new StepFailure(`--require-flutter is set and ${why}`)
          : new StepLeftOut(why);
      }
      const dir = join(input.out, "flutter");
      copyFlutterApp(repoRoot, dir, input.flutter);
      await (cli as Cli).ok(
        [
          "types",
          "--lang",
          "dart",
          "--out",
          join(dir, "lib/orvano_types.dart"),
        ],
        appDir,
      );
      await (input.flutter.kind === "version" ? runOkWhenListed : runOk)(
        "flutter",
        ["pub", "get"],
        { cwd: dir, timeoutMs: 15 * 60_000 },
      );
      const installed = lockedVersion(
        readFileSync(join(dir, "pubspec.lock"), "utf8"),
        "orvano_flutter",
      );
      if (installed !== input.version) {
        throw new StepFailure(
          `flutter pub get took orvano_flutter ${installed ?? "(none)"}, expected ${input.version}.`,
        );
      }
      const flutterPassword = password();
      report.secret(flutterPassword);
      secrets.flutter_email = "flutter@gate.example.com";
      secrets.flutter_password = flutterPassword;
      writeSecrets(input.out, secrets);
      const ran = await runOk("flutter", ["test", "--reporter", "expanded"], {
        cwd: dir,
        env: {
          ORVANO_GATE_URL: input.url,
          ORVANO_GATE_PROJECT: api.project,
          ORVANO_GATE_EMAIL: secrets.flutter_email,
          ORVANO_GATE_PASSWORD: flutterPassword,
        },
        timeoutMs: 15 * 60_000,
      });
      if (!/\+1: All tests passed!/.test(ran.stdout)) {
        throw new StepFailure(
          `Expected one Flutter test to pass:\n${ran.stdout}`,
        );
      }
      note(
        `${flutter}: \`orvano_flutter ${installed}\` signed a user up, wrote a note, read it back typed and signed out.`,
      );
    });
  } catch {
    // The failed step already holds the error; list the steps that never ran.
    report.skip(steps);
  }
  return mcpTranscript;
}

export function makeOut(out: string | undefined, version: string): string {
  const stamp = new Date()
    .toISOString()
    .replace(/[-:]/g, "")
    .replace(/\.\d+Z$/, "Z");
  const dir = resolve(out ?? `alpha-gate-${version}-${stamp}`);
  if (existsSync(dir) && existsSync(join(dir, "report.json"))) {
    throw new StepFailure(
      `${dir} already holds a gate run; pick another --out.`,
    );
  }
  mkdirSync(dir, { recursive: true, mode: 0o700 });
  return dir;
}
