import type { FieldProblem, ProblemBody } from "./types";

/** A problem answer from Orvano: its status, stable `code`, `detail`, `hint` and bad fields. */
export class ApiProblem extends Error {
  readonly status: number;
  readonly code: string;
  readonly detail: string;
  readonly hint: string;
  readonly errors: FieldProblem[];
  /** Whole seconds from `Retry-After`, when the answer had one. */
  readonly retryAfter: number | null;

  constructor(
    status: number,
    body: Partial<ProblemBody>,
    retryAfter: number | null,
  ) {
    super(body.detail ?? `Orvano answered ${status}.`);
    this.name = "ApiProblem";
    this.status = status;
    this.code = body.code ?? "internal.error";
    this.detail = body.detail ?? `Orvano answered ${status}.`;
    this.hint = body.hint ?? "";
    this.errors = body.errors ?? [];
    this.retryAfter = retryAfter;
  }
}

/** The request never got an answer: the network failed or the server is gone. */
export class ApiUnreachable extends Error {
  constructor(cause: unknown) {
    super("Orvano could not be reached.", { cause });
    this.name = "ApiUnreachable";
  }
}

/** Whether an error means "Orvano cannot answer right now": no answer, `503` or `429`. */
export function isUnreachable(error: unknown): boolean {
  return (
    error instanceof ApiUnreachable ||
    (error instanceof ApiProblem &&
      (error.status === 503 || error.status === 429))
  );
}

/** Whether an error is the `401` of a request with no valid session. */
export function isSignedOut(error: unknown): boolean {
  return error instanceof ApiProblem && error.status === 401;
}

let csrfToken: string | null = null;
let onSignedOut: (() => void) | null = null;
let onAccessChanged: (() => void) | null = null;

/** The CSRF token of the cached session, sent as `Orvano-Csrf` on every change. Set from the session read. */
export function setCsrfToken(token: string | null) {
  csrfToken = token;
}

/** Called on any `401`, so the session gate drops the cached session and leads to sign in. */
export function setSignedOutHandler(handler: (() => void) | null) {
  onSignedOut = handler;
}

/**
 * Called on a `403` `auth.role_required` or `auth.forbidden` (spec 0011): the role may have changed since the session
 * was read, so the gate reads it again and the rail and controls follow the new role.
 */
export function setAccessChangedHandler(handler: (() => void) | null) {
  onAccessChanged = handler;
}

type ApiInit = {
  method?: "GET" | "POST" | "PATCH" | "DELETE";
  body?: unknown;
  signal?: AbortSignal;
  /** Extra request headers, such as `Orvano-Invitation-Token`. */
  headers?: Record<string, string>;
  /** The project the call acts in, sent as `Orvano-Project` (spec 0012). Every platform call passes it. */
  project?: string;
};

/**
 * Calls `/v1{path}` on the same origin with the session cookie. A change carries the CSRF header and an
 * `Idempotency-Key`: the one in `init.headers` when given, else a fresh one per user action, and none on a dry run
 * (`Orvano-Dry-Run: true`). Nothing is retried here, so `idempotency.response_unavailable` only reaches the user as an
 * ordinary problem. A problem answer throws {@link ApiProblem}, a failed request {@link ApiUnreachable}. Answers
 * `undefined` for `204`.
 */
export async function apiFetch<T>(
  path: string,
  init: ApiInit = {},
): Promise<T> {
  const method = init.method ?? "GET";
  const headers: Record<string, string> = {
    ...init.headers,
    Accept: "application/json",
  };
  if (init.project !== undefined) {
    headers["Orvano-Project"] = init.project;
  }
  if (init.body !== undefined) {
    headers["Content-Type"] = "application/json";
  }

  if (method !== "GET") {
    if (headers["Orvano-Dry-Run"] === "true") {
      delete headers["Idempotency-Key"];
    } else {
      headers["Idempotency-Key"] ??= crypto.randomUUID();
    }
    if (csrfToken) {
      headers["Orvano-Csrf"] = csrfToken;
    }
  }

  let response: Response;
  try {
    response = await fetch(`/v1${path}`, {
      method,
      headers,
      body: init.body === undefined ? undefined : JSON.stringify(init.body),
      credentials: "same-origin",
      signal: init.signal,
    });
  } catch (error) {
    if (init.signal?.aborted) {
      throw error;
    }
    throw new ApiUnreachable(error);
  }

  if (response.status === 204) {
    return undefined as T;
  }

  const text = await response.text();
  if (!response.ok) {
    let body: Partial<ProblemBody> = {};
    try {
      body = JSON.parse(text) as Partial<ProblemBody>;
    } catch {
      // A proxy's own error page: keep the status, with a generic detail.
    }
    const retry = Number(response.headers.get("Retry-After"));
    const problem = new ApiProblem(
      response.status,
      body,
      Number.isFinite(retry) && retry > 0 ? retry : null,
    );
    if (response.status === 401) {
      csrfToken = null;
      onSignedOut?.();
    }
    if (
      response.status === 403 &&
      (problem.code === "auth.role_required" ||
        problem.code === "auth.forbidden")
    ) {
      onAccessChanged?.();
    }
    throw problem;
  }

  return (text ? JSON.parse(text) : undefined) as T;
}

/** A wait in words, for `Retry-After`: "about 15 minutes", "12 seconds". */
export function waitInWords(seconds: number): string {
  if (seconds >= 90) {
    return `about ${Math.ceil(seconds / 60)} minutes`;
  }
  if (seconds >= 60) {
    return "about a minute";
  }
  return seconds === 1 ? "1 second" : `${seconds} seconds`;
}
