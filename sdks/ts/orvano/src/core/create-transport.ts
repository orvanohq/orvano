// The one transport behind the seam (spec 0019, "Sending a call"): URL and headers, idempotency keys, retries,
// timeouts, problem answers. Who the caller is lives in a `Credential`.

import {
  OrvanoApiError,
  OrvanoError,
  OrvanoNetworkError,
  type FieldProblem,
} from "./errors.ts";
import {
  checkFetch,
  checkProject,
  checkRetries,
  checkTimeout,
  checkUrl,
} from "./options.ts";
import { browserGlobals, isAppRuntime, randomId } from "./runtime.ts";
import type {
  ApiCall,
  FormValue,
  Transport,
  WriteOptions,
} from "./transport.ts";

const credentialModes = ["omit", "same-origin", "include"] as const;

/** The `fetch` credentials mode: whether the browser sends its cookies. */
export type Credentials = (typeof credentialModes)[number];

/**
 * Who the caller is. `createClient` plugs in a user session, `createAdminClient` a server key; the console and
 * `orvano/next` bring their own.
 */
/** The headers a credential adds; `undefined` values are left out. */
export type CredentialHeaders = Readonly<Record<string, string | undefined>>;

export interface Credential {
  /**
   * Headers for this call, asked before each attempt. Decide from `call` (for example `call.authenticated`). A header
   * whose value is `undefined` is left out.
   */
  headers(call: ApiCall): CredentialHeaders | Promise<CredentialHeaders>;
  /** Called once on a `401` of an authenticated call. Answer `true` to send the call again with fresh headers. */
  recover?(error: OrvanoApiError, call: ApiCall): Promise<boolean>;
  /** Sees every `2xx` body of a call that is not a dry run, before the caller does. */
  observe?(call: ApiCall, body: unknown): void | Promise<void>;
}

const userChangedCode = "sdk.user_changed";

/**
 * What a credential's `headers` throws when the user who started a call is no longer the one signed in. The call then
 * fails with the answer it already had, or with this error when it was never sent.
 */
export function userChanged(operation: string): OrvanoError {
  return new OrvanoError(
    `The signed in user changed before ${operation} was sent, so it was not sent.`,
    { code: userChangedCode },
  );
}

/** Whether `error` is the one `userChanged` makes. */
export function isUserChanged(error: unknown): boolean {
  return error instanceof OrvanoError && error.code === userChangedCode;
}

/** The upload each tus request belongs to. */
const uploads = new WeakMap<ApiCall, object>();

/** What `call` is a part of: its upload for a tus request, else the call itself. One user sends all of it. */
export function workOf(call: ApiCall): object {
  return uploads.get(call) ?? call;
}

/** The options of `createTransport`. */
export type TransportOptions = {
  /** The Orvano instance, such as `"https://orvano.example.com"`, or `"/"` for the page's own origin. */
  readonly url: string | URL;
  /** The project a call acts in when the call names none. */
  readonly project?: string;
  readonly fetch?: typeof globalThis.fetch;
  /** Retries after the first attempt of a safe call, 0 to 10. Default 2. */
  readonly retries?: number;
  /** Milliseconds an attempt may take, 0 to 600000, where 0 means none. Default 30000. */
  readonly timeout?: number;
  /** Default `"omit"`, so no cookie ever stands in for the caller. */
  readonly credentials?: Credentials;
  readonly credential?: Credential;
};

/** The longest `Retry-After` a retry waits for, in seconds. A longer one is thrown at once. */
export const maxRetryAfterSeconds = 10;

/** Builds a `Transport` that sends calls with `fetch`. */
export function createTransport(options: TransportOptions): Transport {
  const base = checkUrl(options.url);
  const project =
    options.project === undefined ? undefined : checkProject(options.project);
  const fetchFn = checkFetch(options.fetch);
  const retries = checkRetries(options.retries);
  const timeout = checkTimeout(options.timeout);
  const credentials = options.credentials ?? "omit";
  // Checked at run time too, for callers in plain JavaScript.
  if (!(credentialModes as readonly string[]).includes(credentials)) {
    throw new TypeError(
      'The credentials option must be "omit", "same-origin" or "include".',
    );
  }
  const credential = options.credential;

  return {
    request<T>(call: ApiCall, callOptions?: WriteOptions): Promise<T> {
      return send<T>(call, callOptions, {
        base,
        project,
        fetchFn,
        retries,
        timeout,
        credentials,
        credential,
      });
    },
  };
}

type Settings = {
  readonly base: string;
  readonly project: string | undefined;
  readonly fetchFn: typeof globalThis.fetch;
  readonly retries: number;
  readonly timeout: number;
  readonly credentials: Credentials;
  readonly credential: Credential | undefined;
};

/** What one attempt ended in. */
type Outcome =
  | { readonly kind: "body"; readonly body: unknown }
  | {
      readonly kind: "error";
      readonly error: OrvanoApiError | OrvanoNetworkError;
    };

async function send<T>(
  call: ApiCall,
  options: WriteOptions | undefined,
  settings: Settings,
): Promise<T> {
  const signal = options?.signal;
  signal?.throwIfAborted();

  const projectId =
    call.projectScope === "none"
      ? undefined
      : (call.project ?? settings.project);
  if (call.projectScope === "required" && projectId === undefined) {
    throw new TypeError(
      `${call.operation} needs a project: pass one to the client.`,
    );
  }

  const url = buildUrl(settings.base, call);
  const key =
    call.idempotent && !call.dryRun
      ? (options?.idempotencyKey ?? randomId())
      : undefined;
  const safe = call.method === "GET" || call.dryRun || call.idempotent;
  // A lost answer to a change that holds a secret cannot be replayed (idempotency.response_unavailable), so such a
  // change is retried only after answers that prove it never ran.
  const strict = call.secretResponse && !call.dryRun;

  let recovered = false;
  let failed: OrvanoApiError | OrvanoNetworkError | undefined;
  for (let attempt = 1; ; attempt++) {
    const headers: Record<string, string> = {
      ...call.headers,
      Accept: call.answer === "binary" ? "*/*" : "application/json",
    };
    if (call.body !== undefined) {
      headers["Content-Type"] = "application/json";
    }
    if (projectId !== undefined) {
      headers["Orvano-Project"] = projectId;
    }
    if (call.dryRun) {
      headers["Orvano-Dry-Run"] = "true";
    } else if (key !== undefined) {
      headers["Idempotency-Key"] = key;
    }
    if (settings.credential !== undefined) {
      // A shared refresh may be behind these headers: the caller's abort ends the wait, not the refresh.
      const added = await credentialHeaders(
        settings.credential,
        call,
        signal,
        failed,
      );
      for (const [name, value] of Object.entries(added)) {
        if (value !== undefined) {
          headers[name] = value;
        }
      }
    }

    const outcome = await attemptOnce(call, url, headers, signal, settings);
    if (outcome.kind === "body") {
      if (!call.dryRun && settings.credential?.observe !== undefined) {
        await settings.credential.observe(call, outcome.body);
      }
      return outcome.body as T;
    }

    const error = outcome.error;
    failed = error;
    if (
      error instanceof OrvanoApiError &&
      error.status === 401 &&
      call.authenticated &&
      !recovered &&
      settings.credential?.recover !== undefined
    ) {
      recovered = true;
      if (
        await untilAborted(settings.credential.recover(error, call), signal)
      ) {
        attempt--;
        continue;
      }
      throw error;
    }

    if (!safe || attempt > settings.retries || !isRetryable(error, strict)) {
      throw error;
    }

    const retryAfter =
      error instanceof OrvanoApiError ? error.retryAfter : null;
    if (retryAfter !== null && retryAfter > maxRetryAfterSeconds) {
      throw error;
    }
    await sleep(
      retryAfter !== null ? retryAfter * 1000 : backoff(attempt),
      signal,
    );
  }
}

/** The credential's headers. When the user changed since an attempt that `failed`, throws what that one answered. */
async function credentialHeaders(
  credential: Credential,
  call: ApiCall,
  signal: AbortSignal | undefined,
  failed: OrvanoApiError | OrvanoNetworkError | undefined,
): Promise<CredentialHeaders> {
  try {
    return await untilAborted(
      Promise.resolve(credential.headers(call)),
      signal,
    );
  } catch (error) {
    throw failed !== undefined && isUserChanged(error) ? failed : error;
  }
}

/** Whether a failed attempt of a safe call may be sent again. */
export function isRetryable(
  error: OrvanoApiError | OrvanoNetworkError,
  strict: boolean,
): boolean {
  if (error instanceof OrvanoNetworkError) {
    return !strict;
  }
  switch (error.status) {
    case 429:
    case 503:
      return true;
    case 502:
    case 504:
      return !strict;
    case 409:
      return error.code === "idempotency.in_progress";
    default:
      return false;
  }
}

/** The wait before retry `attempt` + 1 with no `Retry-After`: 500 ms × 2^(attempt − 1), half fixed, half random. */
export function backoff(attempt: number): number {
  const base = 500 * 2 ** (attempt - 1);
  return base / 2 + Math.random() * (base / 2);
}

/** Rejects with the signal's reason when it aborts before `promise` settles; `promise` itself goes on. */
export function untilAborted<T>(
  promise: Promise<T>,
  signal: AbortSignal | undefined,
): Promise<T> {
  if (signal === undefined) {
    return promise;
  }
  signal.throwIfAborted();
  return new Promise<T>((resolve, reject) => {
    const onAbort = () => {
      reject(signal.reason);
    };
    signal.addEventListener("abort", onAbort, { once: true });
    promise.then(
      (value) => {
        signal.removeEventListener("abort", onAbort);
        resolve(value);
      },
      (error: unknown) => {
        signal.removeEventListener("abort", onAbort);
        reject(error);
      },
    );
  });
}

/** Waits `ms`, or rejects with the signal's reason when it aborts first. */
export function sleep(ms: number, signal?: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal?.aborted) {
      reject(signal.reason);
      return;
    }
    const onAbort = () => {
      clearTimeout(timer);
      reject(signal?.reason);
    };
    const timer = setTimeout(() => {
      signal?.removeEventListener("abort", onAbort);
      resolve();
    }, ms);
    signal?.addEventListener("abort", onAbort, { once: true });
  });
}

/**
 * Refuses a path one of whose parts is empty, `.` or `..`: a URL drops such a part, so the call would reach another
 * operation than the one its caller named. Generated code escapes every argument, so only these values get here.
 */
function checkPath(call: ApiCall): void {
  for (const part of call.path.split("/").slice(1)) {
    if (part === "" || part === "." || part === "..") {
      throw new TypeError(
        `${call.operation}: an ID or a name in its path is empty, "." or "..".`,
      );
    }
  }
}

function buildUrl(base: string, call: ApiCall): string {
  checkPath(call);
  if (base === "" && typeof browserGlobals().location?.href !== "string") {
    throw new TypeError(
      `The url "/" needs a page to resolve against; ${call.operation} has none here.`,
    );
  }

  const query = new URLSearchParams();
  for (const [name, value] of Object.entries(call.query ?? {})) {
    if (value !== null && value !== undefined) {
      query.append(name, String(value));
    }
  }
  const search = query.toString();
  return base + call.path + (search === "" ? "" : `?${search}`);
}

const timedOutMark = Symbol("timed out");

/** A `multipart/form-data` body (spec 0041): a `Blob` as a file part, text as text, an object as a JSON part. */
function formData(
  form: Readonly<Record<string, FormValue | undefined>>,
): FormData {
  const data = new FormData();
  for (const [name, value] of Object.entries(form)) {
    if (value === undefined) {
      continue;
    }
    if (typeof value === "string") {
      data.append(name, value);
    } else if (value instanceof Blob) {
      data.append(name, value);
    } else {
      data.append(
        name,
        new Blob([JSON.stringify(value)], { type: "application/json" }),
      );
    }
  }
  return data;
}

async function attemptOnce(
  call: ApiCall,
  url: string,
  headers: Record<string, string>,
  signal: AbortSignal | undefined,
  settings: Settings,
): Promise<Outcome> {
  // One controller for the caller's signal and the timeout, joined by hand: AbortSignal.any is missing on some
  // React Native engines.
  // An abort before the listener is there would not be heard.
  signal?.throwIfAborted();
  const controller = new AbortController();
  const onAbort = () => {
    controller.abort(signal?.reason);
  };
  signal?.addEventListener("abort", onAbort, { once: true });
  const timer =
    settings.timeout > 0
      ? setTimeout(() => {
          controller.abort(timedOutMark);
        }, settings.timeout)
      : undefined;

  try {
    const init: RequestInit = {
      method: call.method,
      headers,
      // A form is built again for every attempt; fetch sets its Content-Type with the boundary.
      body:
        call.form !== undefined
          ? formData(call.form)
          : call.body === undefined
            ? undefined
            : JSON.stringify(call.body),
      signal: controller.signal,
    };
    // Only apps have cookies to leave out; some server runtimes refuse the field.
    if (isAppRuntime()) {
      init.credentials = settings.credentials;
    }

    let response: Response;
    let text: string;
    try {
      response = await settings.fetchFn(url, init);
      if (call.answer === "binary" && response.ok && response.status !== 204) {
        return { kind: "body", body: await response.blob() };
      }
      text = await response.text();
    } catch (failure) {
      if (signal?.aborted) {
        throw signal.reason;
      }
      const timedOut =
        controller.signal.aborted && controller.signal.reason === timedOutMark;
      return {
        kind: "error",
        error: new OrvanoNetworkError(call.operation, timedOut, failure),
      };
    }

    return read(call, response, text);
  } finally {
    if (timer !== undefined) {
      clearTimeout(timer);
    }
    signal?.removeEventListener("abort", onAbort);
  }
}

function read(call: ApiCall, response: Response, text: string): Outcome {
  const headerRequestId = response.headers.get("Orvano-Request-Id");

  if (response.status >= 200 && response.status < 300) {
    if (text === "") {
      return { kind: "body", body: undefined };
    }
    try {
      return { kind: "body", body: JSON.parse(text) as unknown };
    } catch {
      return {
        kind: "error",
        error: unexpected(call, response.status, headerRequestId, null),
      };
    }
  }

  const retryAfter = parseRetryAfter(response.headers.get("Retry-After"));
  let body: unknown;
  try {
    body = text === "" ? undefined : JSON.parse(text);
  } catch {
    body = undefined;
  }
  if (
    typeof body !== "object" ||
    body === null ||
    typeof (body as { code?: unknown }).code !== "string"
  ) {
    return {
      kind: "error",
      error: unexpected(call, response.status, headerRequestId, retryAfter),
    };
  }

  const problem = body as Record<string, unknown>;
  return {
    kind: "error",
    error: new OrvanoApiError({
      status: response.status,
      code: problem.code as string,
      title: stringOr(problem.title, ""),
      detail: stringOr(problem.detail, `Orvano answered ${response.status}.`),
      hint: stringOr(problem.hint, ""),
      docsUrl: stringOr(problem.docs_url, null),
      requestId: stringOr(problem.request_id, headerRequestId),
      errors: Array.isArray(problem.errors)
        ? (problem.errors as FieldProblem[])
        : [],
      retryAfter,
      operation: call.operation,
    }),
  };
}

function unexpected(
  call: ApiCall,
  status: number,
  requestId: string | null,
  retryAfter: number | null,
): OrvanoApiError {
  return new OrvanoApiError({
    status,
    code: "sdk.unexpected_response",
    title: "Unexpected response",
    detail: `Orvano answered ${status} with a body the SDK could not read.`,
    hint: "A proxy in front of Orvano may have answered. Check the server and any proxy between you.",
    docsUrl: null,
    requestId,
    errors: [],
    retryAfter,
    operation: call.operation,
  });
}

function stringOr<T extends string | null>(
  value: unknown,
  fallback: T,
): string | T {
  return typeof value === "string" ? value : fallback;
}

/** `Retry-After` in whole seconds: a number of seconds, or an HTTP date turned into seconds from now. */
export function parseRetryAfter(value: string | null): number | null {
  if (value === null) {
    return null;
  }
  const trimmed = value.trim();
  if (/^\d+$/.test(trimmed)) {
    return Number(trimmed);
  }
  const date = Date.parse(trimmed);
  if (Number.isNaN(date)) {
    return null;
  }

  return Math.max(0, Math.ceil((date - Date.now()) / 1000));
}

/** One tus 1.0.0 request of a resumable upload (spec 0045). */
export type TusRequest = {
  /** The operation it stands for, such as `upload.append`, for errors and the credential. */
  readonly operation: string;
  readonly method: "POST" | "HEAD" | "PATCH" | "DELETE";
  /** The path, such as `/v1/storage/photos/uploads/upl_...`. */
  readonly path: string;
  /** The project of a management call; else the transport's. */
  readonly project?: string;
  /** The tus headers (`Upload-Length`, `Upload-Offset`, ...); `Tus-Resumable` is added. */
  readonly headers: Readonly<Record<string, string>>;
  /** The upload it belongs to, any object: every request with the same one is sent as the same user, or not at all. */
  readonly upload?: object;
  /** A chunk's bytes, sent as `application/offset+octet-stream`. */
  readonly body?: Blob;
  /** Milliseconds this attempt may take, 0 for none. */
  readonly timeout: number;
  readonly signal?: AbortSignal;
};

/** A `2xx` answer to a tus request: its status, headers and decoded JSON body (or `undefined`). */
export type TusAnswer = {
  readonly status: number;
  readonly headers: Headers;
  readonly body: unknown;
};

/** Sends one tus request; a refusal throws `OrvanoApiError`, a failed or timed out send `OrvanoNetworkError`. */
export type TusSender = (request: TusRequest) => Promise<TusAnswer>;

/**
 * The core only sender behind resumable uploads (spec 0045, AC-20): the same address, project, `fetch`, credential and
 * `401` recovery as `createTransport`, but no retries (the upload decides what to send again) and the caller's own
 * timeout for each attempt. It stays outside the `Transport` seam.
 */
export function createTusSender(options: TransportOptions): TusSender {
  const base = checkUrl(options.url);
  const project =
    options.project === undefined ? undefined : checkProject(options.project);
  const fetchFn = checkFetch(options.fetch);
  const credentials = options.credentials ?? "omit";
  const credential = options.credential;

  return async (request) => {
    const signal = request.signal;
    signal?.throwIfAborted();
    const projectId = request.project ?? project;
    if (projectId === undefined) {
      throw new TypeError(
        `${request.operation} needs a project: pass one to the client.`,
      );
    }
    // What the credential sees: the call this request belongs to. A HEAD reads like a GET.
    const call: ApiCall = {
      operation: request.operation,
      method: request.method === "HEAD" ? "GET" : request.method,
      path: request.path,
      authenticated: true,
      projectScope: "required",
      project: projectId,
      idempotent: false,
      dryRun: false,
      secretResponse: false,
    };
    const url = buildUrl(base, call);
    if (request.upload !== undefined) {
      uploads.set(call, request.upload);
    }

    let recovered = false;
    let failed: OrvanoApiError | undefined;
    for (;;) {
      const headers: Record<string, string> = {
        ...request.headers,
        "Tus-Resumable": "1.0.0",
        Accept: "application/json",
        "Orvano-Project": projectId,
      };
      if (request.body !== undefined) {
        headers["Content-Type"] = "application/offset+octet-stream";
      }
      if (credential !== undefined) {
        const added = await credentialHeaders(credential, call, signal, failed);
        for (const [name, value] of Object.entries(added)) {
          if (value !== undefined) {
            headers[name] = value;
          }
        }
      }

      // An abort before the listener is there would not be heard.
      signal?.throwIfAborted();
      const controller = new AbortController();
      const onAbort = () => {
        controller.abort(signal?.reason);
      };
      signal?.addEventListener("abort", onAbort, { once: true });
      const timer =
        request.timeout > 0
          ? setTimeout(() => {
              controller.abort(timedOutMark);
            }, request.timeout)
          : undefined;
      let response: Response;
      let text: string;
      try {
        const init: RequestInit = {
          method: request.method,
          headers,
          body: request.body,
          signal: controller.signal,
        };
        if (isAppRuntime()) {
          init.credentials = credentials;
        }
        response = await fetchFn(url, init);
        text = request.method === "HEAD" ? "" : await response.text();
      } catch (failure) {
        if (signal?.aborted) {
          throw signal.reason;
        }
        const timedOut =
          controller.signal.aborted &&
          controller.signal.reason === timedOutMark;
        throw new OrvanoNetworkError(request.operation, timedOut, failure);
      } finally {
        if (timer !== undefined) {
          clearTimeout(timer);
        }
        signal?.removeEventListener("abort", onAbort);
      }

      // A HEAD refusal has no body to read: build the problem from its status.
      if (request.method === "HEAD" && !response.ok) {
        const error = new OrvanoApiError({
          status: response.status,
          code:
            response.status === 404
              ? "storage.upload_not_found"
              : "sdk.unexpected_response",
          title: "",
          detail: `Orvano answered ${response.status} to HEAD.`,
          hint: "",
          docsUrl: null,
          requestId: response.headers.get("Orvano-Request-Id"),
          errors: [],
          retryAfter: parseRetryAfter(response.headers.get("Retry-After")),
          operation: request.operation,
        });
        if (
          response.status === 401 &&
          !recovered &&
          credential?.recover !== undefined
        ) {
          recovered = true;
          failed = error;
          if (await untilAborted(credential.recover(error, call), signal)) {
            continue;
          }
        }
        throw error;
      }

      const outcome = read(call, response, text);
      if (outcome.kind === "body") {
        return {
          status: response.status,
          headers: response.headers,
          body: outcome.body,
        };
      }
      const error = outcome.error;
      if (
        error instanceof OrvanoApiError &&
        error.status === 401 &&
        !recovered &&
        credential?.recover !== undefined
      ) {
        recovered = true;
        failed = error;
        if (await untilAborted(credential.recover(error, call), signal)) {
          continue;
        }
      }
      throw error;
    }
  };
}
