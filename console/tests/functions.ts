import type {
  FunctionBuild,
  FunctionDeployment,
  FunctionGitHubLink,
  FunctionInfo,
  FunctionRun,
  FunctionRunDetail,
  FunctionTrigger,
  LogEntry,
} from "@orvano/management";

import { page, type ApiMock } from "./fixtures";
import { projectPath } from "./helpers";

/** The functions of `sampleProject` (spec 0068). */
export const fnId = "fnc_01jf8k2m4q0000000000000001";
export const buildId = "bld_01jf8k2m4q0000000000000001";
export const deploymentId = "dpl_01jf8k2m4q0000000000000001";
export const runId = "run_01jf8k2m4q0000000000000001";
export const triggerId = "trg_01jf8k2m4q0000000000000001";

/** A function named `hello` on Node.js 22 with an active deployment. */
export function fnInfo(extra: Partial<FunctionInfo> = {}): FunctionInfo {
  return {
    id: fnId,
    name: "hello",
    runtime: "node22",
    created_at: "2026-12-01T10:00:00.000000Z",
    updated_at: "2026-12-02T10:00:00.000000Z",
    latest_build: {
      id: buildId,
      status: "succeeded",
      created_at: "2026-12-02T10:00:00.000000Z",
    },
    timeout_ms: 10_000,
    memory_mb: 256,
    concurrency: 5,
    active_deployment: {
      id: deploymentId,
      build_id: buildId,
      activated_at: "2026-12-02T10:01:00.000000Z",
    },
    invoke: [],
    ...extra,
  } as FunctionInfo;
}

export function build(extra: Partial<FunctionBuild> = {}): FunctionBuild {
  return {
    id: buildId,
    function: "hello",
    runtime: "node22",
    base_image: "orvano/runtime-node:22",
    base_image_id: null,
    status: "succeeded",
    failure: null,
    source_bytes: 2048,
    source_sha256: "a".repeat(64),
    log_lines: 2,
    log_truncated: false,
    created_at: "2026-12-02T10:00:00.000000Z",
    started_at: "2026-12-02T10:00:01.000000Z",
    finished_at: "2026-12-02T10:00:31.000000Z",
    duration_ms: 30_000,
    deploy: true,
    deployment_id: deploymentId,
    git: null,
    ...extra,
  } as FunctionBuild;
}

export function deployment(
  extra: Partial<FunctionDeployment> = {},
): FunctionDeployment {
  return {
    id: deploymentId,
    function: "hello",
    build_id: buildId,
    runtime: "node22",
    base_image: "orvano/runtime-node:22",
    active: true,
    created_at: "2026-12-02T10:01:00.000000Z",
    activated_at: "2026-12-02T10:01:00.000000Z",
    ...extra,
  } as FunctionDeployment;
}

export function run(extra: Partial<FunctionRun> = {}): FunctionRun {
  return {
    id: runId,
    function_id: fnId,
    deployment_id: deploymentId,
    parent_run_id: null,
    trigger: "http",
    trigger_id: null,
    caller_type: "guest",
    caller_id: null,
    method: "POST",
    depth: 0,
    request_id: "req_01jf8k2m4q0000000000000001",
    outcome: "ok",
    status: 200,
    duration_ms: 42,
    cold_start: true,
    started_at: "2026-12-03T10:00:00.000000Z",
    ...extra,
  } as FunctionRun;
}

export function runDetail(
  extra: Partial<FunctionRunDetail> = {},
): FunctionRunDetail {
  return {
    ...run(),
    logs: [
      {
        at: "2026-12-03T10:00:00.010000Z",
        stream: "stdout",
        level: "info",
        message: "hello \u001b[31mred\u001b[0m",
        fields: { order: 7 },
      },
    ],
    logs_dropped: 0,
    logs_complete: true,
    ...extra,
  } as FunctionRunDetail;
}

let seq = 100;

/** A log entry of `hello`; each new one gets the next `seq`. */
export function logEntry(extra: Partial<LogEntry> = {}): LogEntry {
  seq += 1;
  return {
    id: String(seq),
    at: "2026-12-03T10:00:00.000000Z",
    service: "functions",
    level: "info",
    message: `line ${seq}`,
    request_id: null,
    fields: null,
    method: null,
    route: null,
    operation: null,
    status: null,
    duration_ms: null,
    error_code: null,
    actor_type: null,
    actor_id: null,
    function_id: fnId,
    run_id: null,
    stream: "stdout",
    outcome: null,
    ...extra,
  } as LogEntry;
}

export function trigger(extra: Partial<FunctionTrigger> = {}): FunctionTrigger {
  return {
    id: triggerId,
    function: "hello",
    kind: "event",
    events: ["user.created"],
    cron: null,
    time_zone: null,
    description: "Welcome new users",
    enabled: true,
    next_run_at: null,
    dropped_firings: 0,
    last_run: null,
    created_at: "2026-12-02T10:00:00.000000Z",
    updated_at: "2026-12-02T10:00:00.000000Z",
    ...extra,
  } as FunctionTrigger;
}

export function githubLink(
  extra: Partial<FunctionGitHubLink> = {},
): FunctionGitHubLink {
  return {
    function: "hello",
    repository_id: 42,
    repository: "acme/functions",
    branch: "main",
    folder: "hello",
    created_at: "2026-12-02T10:00:00.000000Z",
    updated_at: "2026-12-02T10:00:00.000000Z",
    last_build: null,
    ...extra,
  } as FunctionGitHubLink;
}

/** A function tab's address. */
export function functionPath(tab = "", name = "hello", extra = "") {
  return `${projectPath(`/project/functions/${tab}`)}&function=${name}${extra}`;
}

/** Answers the list, the function and its empty tabs for `fn`. */
export function answerFunction(api: ApiMock, fn: FunctionInfo = fnInfo()) {
  const base = `/v1/functions/${fn.name}`;
  api.set("GET /v1/functions", { status: 200, body: page([fn]) });
  api.set(`GET ${base}`, { status: 200, body: fn });
  api.set(`GET ${base}/builds`, { status: 200, body: page([]) });
  api.set(`GET ${base}/deployments`, { status: 200, body: page([]) });
  api.set(`GET ${base}/runs`, { status: 200, body: page([]) });
  api.set(`GET ${base}/triggers`, { status: 200, body: { data: [] } });
  api.set("GET /v1/logs", { status: 200, body: page([]) });
}

/** The GitHub App and one installation. */
export function answerGitHubApp(api: ApiMock) {
  api.set("GET /v1/github/app", {
    status: 200,
    body: {
      app: {
        app_id: 1,
        slug: "orvano-test",
        name: "Orvano test",
        owner: "acme",
        owner_type: "Organization",
        html_url: "https://github.com/apps/orvano-test",
        install_url: "https://github.com/apps/orvano-test/installations/new",
        settings_url:
          "https://github.com/organizations/acme/settings/apps/orvano-test",
        created_at: "2026-12-01T10:00:00Z",
      },
      webhook_url: "https://orvano.example.com/v1/github/webhook",
      last_delivery_at: null,
      public_url_check: { result: "likely", reason: "public" },
    },
  });
  api.set("GET /v1/github/installations", {
    status: 200,
    body: page([
      {
        id: 7,
        account: "acme",
        account_type: "Organization",
        repository_selection: "all",
        html_url: "https://github.com/acme",
      },
    ]),
  });
}
