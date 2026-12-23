// The private alpha gate (spec 0040). Run it with Node 26 from a checkout of the release tag, after `pnpm install`:
//
//   ORVANO_GATE_SETUP_TOKEN=... node tools/alpha-gate/src/gate.ts run --url https://orvano.example.com --version 0.3.0-alpha.3
//   ORVANO_AGENT_TOKEN=ora_... node tools/alpha-gate/src/gate.ts mcp --url https://orvano.example.com list
//   ORVANO_AGENT_TOKEN=ora_... node tools/alpha-gate/src/gate.ts mcp --url https://orvano.example.com call <tool> '<json>'
//   node tools/alpha-gate/src/gate.ts token issue --out <run folder> [--name <name>]
//   node tools/alpha-gate/src/gate.ts token revoke --out <run folder> --id agt_...
//
// tools/alpha-gate/README.md is the checklist around it.

import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { parseArgs } from "node:util";

import { AdminApi, field } from "./api.ts";
import { run } from "./exec.ts";
import { Mcp } from "./mcp.ts";
import {
  GateInputError,
  agentToken,
  flutterSource,
  releaseVersion,
  sdkSource,
  serverUrl,
  setupToken,
} from "./options.ts";
import { Report, StepFailure } from "./report.ts";
import {
  gateRun,
  makeOut,
  readSecrets,
  repoRoot,
  writeSecrets,
} from "./run.ts";

const usage = `Usage:
  gate.ts run --url <url> --version <version> [--cli <path>] [--sdk <version|file.tgz>] [--digests <file>] [--out <dir>]
          [--flutter-sdk <folder with orvano/ and orvano_flutter/>] [--require-flutter]
      (the setup token in ORVANO_GATE_SETUP_TOKEN)
  gate.ts mcp --url <url> list | call <tool> [<json arguments>]
      (the agent token in ORVANO_AGENT_TOKEN)
  gate.ts token issue --out <run folder> [--name <name>]
  gate.ts token revoke --out <run folder> --id <agt_...>`;

async function commit(): Promise<string> {
  const head = await run("git", ["rev-parse", "--short=12", "HEAD"], {
    cwd: repoRoot,
  });
  const dirty = await run("git", ["status", "--porcelain"], { cwd: repoRoot });
  const sha = head.code === 0 ? head.stdout.trim() : "unknown";
  return dirty.stdout.trim() === "" ? sha : `${sha} (with uncommitted changes)`;
}

async function runCommand(args: string[]): Promise<number> {
  const { values } = parseArgs({
    args,
    options: {
      url: { type: "string" },
      version: { type: "string" },
      cli: { type: "string" },
      sdk: { type: "string" },
      digests: { type: "string" },
      out: { type: "string" },
      "flutter-sdk": { type: "string" },
      "require-flutter": { type: "boolean", default: false },
    },
    strict: true,
  });
  if (values.url === undefined || values.version === undefined) {
    throw new GateInputError("run needs --url and --version.");
  }
  const url = serverUrl(values.url);
  const version = releaseVersion(values.version);
  const token = setupToken(process.env.ORVANO_GATE_SETUP_TOKEN);
  const sdk = sdkSource(
    values.sdk === undefined ? undefined : resolveTgz(values.sdk),
    version,
  );
  const folder = values["flutter-sdk"];
  const flutter = flutterSource(
    folder === undefined ? undefined : resolve(folder),
    version,
  );
  const out = makeOut(values.out, version);
  const digests =
    values.digests === undefined ? "" : readFileSync(values.digests, "utf8");
  const report = new Report(
    {
      version,
      url,
      mode: url === "http://localhost" ? "local" : "live",
      startedAt: new Date().toISOString(),
      node: process.versions.node,
      platform: `${process.platform} ${process.arch}`,
      digests,
      sdk:
        sdk.kind === "version"
          ? `orvano@${sdk.version} from npm`
          : `packed file ${sdk.path}`,
      cli:
        values.cli === undefined
          ? `the GitHub Release archive of v${version}`
          : `--cli ${values.cli}`,
      flutter:
        flutter.kind === "version"
          ? `orvano_flutter ${flutter.version} from pub.dev`
          : `stamped folder ${flutter.path}`,
      commit: await commit(),
    },
    out,
  );
  console.log(`Private alpha gate: ${version} at ${url}\nWriting to ${out}\n`);
  const transcript = await gateRun(
    {
      url,
      version,
      setupToken: token,
      cli: values.cli === undefined ? undefined : resolve(values.cli),
      sdk,
      flutter,
      requireFlutter: values["require-flutter"],
      digests: values.digests,
      out,
    },
    report,
  );
  const extra = [
    "## MCP calls of the scripted agent step",
    "",
    transcript === "" ? "The step did not run." : transcript,
    "",
    "## The coding agent's own run (AC-13)",
    "",
    "Record here: the agent and model, its goal, each call it chose and its result.",
  ].join("\n");
  report.write(extra);
  console.log(`\n${report.passed ? "PASSED" : "FAILED"}: ${out}/report.md`);
  return report.passed ? 0 : 1;
}

function resolveTgz(value: string): string {
  return value.endsWith(".tgz") ? resolve(value) : value;
}

async function mcpCommand(args: string[]): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    options: { url: { type: "string" } },
    allowPositionals: true,
    strict: true,
  });
  if (values.url === undefined) {
    throw new GateInputError("mcp needs --url.");
  }
  const mcp = await Mcp.connect(
    serverUrl(values.url),
    agentToken(process.env.ORVANO_AGENT_TOKEN),
    "orvano-alpha-gate-agent",
  );
  try {
    const [action, tool, json] = positionals;
    if (action === "list") {
      console.log(JSON.stringify(await mcp.tools(), null, 2));
      return 0;
    }
    if (action === "call" && tool !== undefined) {
      const parsed: unknown = json === undefined ? {} : JSON.parse(json);
      if (
        typeof parsed !== "object" ||
        parsed === null ||
        Array.isArray(parsed)
      ) {
        throw new GateInputError("The arguments must be one JSON object.");
      }
      const answer = await mcp.call(tool, parsed as Record<string, unknown>);
      console.log(
        JSON.stringify(
          {
            isError: answer.isError,
            structuredContent: answer.structured,
            text: answer.text,
          },
          null,
          2,
        ),
      );
      return answer.isError ? 1 : 0;
    }
    throw new GateInputError(
      "mcp takes list, or call <tool> [<json arguments>].",
    );
  } finally {
    await mcp.close();
  }
}

/** An admin session from a run's secrets.json, signing in again when the stored one has ended. */
async function adminFrom(out: string): Promise<AdminApi> {
  const secrets = readSecrets(resolve(out));
  const api = new AdminApi(secrets.url);
  api.project = secrets.project;
  if (
    secrets.session_cookie !== undefined &&
    secrets.csrf_token !== undefined
  ) {
    api.useSession(secrets.session_cookie, secrets.csrf_token);
    const session = await api.send("GET", "/v1/account/session");
    if (session.status === 200) {
      return api;
    }
  }
  const signedIn = await api.expect(200, "POST", "/v1/account/sessions", {
    email: secrets.admin_email,
    password: secrets.admin_password,
  });
  await api.adoptSession(signedIn, "POST /v1/account/sessions");
  const session = api.session;
  if (session !== undefined) {
    writeSecrets(resolve(out), {
      ...secrets,
      session_cookie: session.cookie,
      csrf_token: session.csrf,
    });
  }
  return api;
}

async function tokenCommand(args: string[]): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    options: {
      out: { type: "string" },
      name: { type: "string" },
      id: { type: "string" },
    },
    allowPositionals: true,
    strict: true,
  });
  if (values.out === undefined) {
    throw new GateInputError("token needs --out, the folder of the gate run.");
  }
  const api = await adminFrom(values.out);
  if (positionals[0] === "issue") {
    const issued = await api.expect(
      201,
      "POST",
      "/v1/agent_tokens",
      {
        name: values.name ?? "coding-agent",
        scopes: ["database.read", "database.write"],
        expires_in_seconds: 3600,
      },
      { project: true },
    );
    console.error(
      `Issued ${field(issued, "id", "POST /v1/agent_tokens")} for one hour.`,
    );
    console.log(field(issued, "token", "POST /v1/agent_tokens"));
    return 0;
  }
  if (positionals[0] === "revoke" && values.id !== undefined) {
    await api.expect(
      204,
      "DELETE",
      `/v1/agent_tokens/${values.id}`,
      undefined,
      { project: true },
    );
    console.error(`Revoked ${values.id}.`);
    return 0;
  }
  throw new GateInputError("token takes issue, or revoke --id <agt_...>.");
}

async function main(): Promise<number> {
  const [command, ...rest] = process.argv.slice(2);
  try {
    switch (command) {
      case "run":
        return await runCommand(rest);
      case "mcp":
        return await mcpCommand(rest);
      case "token":
        return await tokenCommand(rest);
      default:
        console.error(usage);
        return 2;
    }
  } catch (error) {
    if (error instanceof GateInputError || error instanceof StepFailure) {
      console.error(error.message);
      return 2;
    }
    // A refused token or an unreachable server: one line a person or an agent can act on, not a stack trace.
    console.error(
      `gate.ts ${command ?? ""} failed: ${error instanceof Error ? error.message : String(error)}`,
    );
    return 1;
  }
}

process.exitCode = await main();
