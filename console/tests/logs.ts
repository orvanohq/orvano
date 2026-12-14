import type { LogEntry, RequestExplanation } from "@orvano/management";

import { page, type ApiMock } from "./fixtures";
import { fnId, fnInfo } from "./functions";
import { projectPath } from "./helpers";

/** The Logs page helpers (spec 0071). */
export const requestId = "req_01jf8k2m4q0000000000000009";

/** The Logs page with an optional query string (without `?`). */
export function logsPath(query = "") {
  return `${projectPath("/project/logs/")}${query ? `&${query}` : ""}`;
}

let seq = 5_000;

/** A log entry; an `api` entry by default, each new one with the next `seq`. */
export function logEntry(extra: Partial<LogEntry> = {}): LogEntry {
  seq += 1;
  return {
    id: String(seq),
    at: "2026-12-03T10:00:00.000000Z",
    service: "api",
    level: "warn",
    message: `GET /v1/functions 404 in 12 ms (function.not_found) ${seq}`,
    request_id: requestId,
    fields: null,
    method: "GET",
    route: "/v1/functions/{name}",
    operation: "function.get",
    status: 404,
    duration_ms: 12,
    error_code: "function.not_found",
    actor_type: "account",
    actor_id: "acc_01jf8k2m4q0000000000000001",
    function_id: null,
    run_id: null,
    stream: null,
    outcome: null,
    ...extra,
  } as LogEntry;
}

/** A function line of `hello`. */
export function functionLine(extra: Partial<LogEntry> = {}): LogEntry {
  return logEntry({
    service: "functions",
    level: "info",
    message: "hello from the function",
    method: null,
    route: null,
    operation: null,
    status: null,
    duration_ms: null,
    error_code: null,
    function_id: fnId,
    stream: "stdout",
    ...extra,
  });
}

/** `log.explain` for `requestId`: a failed call with its catalog entry. */
export function explanation(
  extra: Partial<RequestExplanation> = {},
): RequestExplanation {
  return {
    request_id: requestId,
    summary:
      "GET /v1/functions/{name} answered 404 function.not_found: Function not found.",
    request: {
      at: "2026-12-03T10:00:00.000000Z",
      method: "GET",
      route: "/v1/functions/{name}",
      operation: "function.get",
      status: 404,
      duration_ms: 12,
      error_code: "function.not_found",
      actor_type: "account",
      actor_id: "acc_01jf8k2m4q0000000000000001",
    },
    error: {
      code: "function.not_found",
      status: 404,
      title: "Function not found",
      description: "No function of this project has that name.",
      hint: "Check the name with function.list.",
      docs_url: "https://orvano.dev/docs/api/errors/#function.not_found",
    },
    functions: [],
    functions_truncated: false,
    ...extra,
  };
}

/** Answers `log.list` with these pages in turn (the last one repeats). */
export function answerLogs(api: ApiMock, ...pages: LogEntry[][]) {
  api.set(
    "GET /v1/logs",
    ...pages.map((data, i) => ({
      status: 200,
      body: page(data, i < pages.length - 1 ? `cursor-${i + 1}` : null),
    })),
  );
}

/** `hello` in the function list, so names show. */
export function answerFunctions(api: ApiMock) {
  api.set("GET /v1/functions", { status: 200, body: page([fnInfo()]) });
}

/** The query of the `n`th `log.list` call (the last by default). */
export function logQuery(api: ApiMock, n = -1): URLSearchParams {
  const sent = api.sent("GET /v1/logs");
  return new URLSearchParams(sent.at(n)?.search ?? "");
}
