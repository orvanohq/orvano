import type { OrvanoErrorCode } from "../generated/server/errors.ts";

/** A code from Orvano's error catalog, or one this SDK version does not know yet. */
export type ErrorCode = OrvanoErrorCode | (string & {});

/** One bad field of a `request.validation_failed` problem (spec 0006). */
export type FieldProblem = {
  readonly in: string;
  readonly field: string;
  readonly code: string;
  readonly detail: string;
};

/** The base of every error the SDK throws on purpose. */
export class OrvanoError extends Error {
  /**
   * A stable code to branch on. Every `OrvanoApiError` has one; an error the SDK makes with no answer behind it may
   * carry one too, in the `sdk.` area (such as `sdk.server_only`).
   */
  readonly code?: ErrorCode;

  constructor(
    message: string,
    options?: { readonly cause?: unknown; readonly code?: ErrorCode },
  ) {
    super(
      message,
      options?.cause === undefined ? undefined : { cause: options.cause },
    );
    this.name = "OrvanoError";
    if (options?.code !== undefined) {
      this.code = options.code;
    }
  }
}

/** What an `OrvanoApiError` is built from. */
export type ApiErrorInit = {
  readonly status: number;
  readonly code: ErrorCode;
  readonly title: string;
  readonly detail: string;
  readonly hint: string;
  readonly docsUrl: string | null;
  readonly requestId: string | null;
  readonly errors: readonly FieldProblem[];
  readonly retryAfter: number | null;
  readonly operation: string;
};

/**
 * Orvano answered, and the answer was a failure: a problem body (spec 0006) with its stable `code`, or an answer the
 * SDK could not read (`sdk.unexpected_response`). Branch on `code`, never on `message`.
 */
export class OrvanoApiError extends OrvanoError {
  readonly status: number;
  readonly code: ErrorCode;
  readonly title: string;
  readonly detail: string;
  readonly hint: string;
  readonly docsUrl: string | null;
  readonly requestId: string | null;
  readonly errors: readonly FieldProblem[];
  /** Whole seconds from `Retry-After`, or `null` when the answer had none. */
  readonly retryAfter: number | null;
  /** The operation ID of the call, such as `auth.sign_in_with_password`. */
  readonly operation: string;

  constructor(init: ApiErrorInit) {
    super(init.detail);
    this.name = "OrvanoApiError";
    this.status = init.status;
    this.code = init.code;
    this.title = init.title;
    this.detail = init.detail;
    this.hint = init.hint;
    this.docsUrl = init.docsUrl;
    this.requestId = init.requestId;
    this.errors = init.errors;
    this.retryAfter = init.retryAfter;
    this.operation = init.operation;
  }
}

/** The request got no answer: the network failed, the server is gone, or the attempt timed out. */
export class OrvanoNetworkError extends OrvanoError {
  readonly timedOut: boolean;
  readonly operation: string;

  constructor(operation: string, timedOut: boolean, cause: unknown) {
    super(
      timedOut
        ? `Orvano did not answer ${operation} in time.`
        : `Orvano could not be reached for ${operation}.`,
      { cause },
    );
    this.name = "OrvanoNetworkError";
    this.timedOut = timedOut;
    this.operation = operation;
  }
}

/**
 * Whether `error` is an answer from Orvano, and when `code` is given, one with that code.
 *
 * ```ts
 * if (isOrvanoError(error, "auth.invalid_credentials")) showWrongPassword();
 * ```
 */
export function isOrvanoError(
  error: unknown,
  code?: ErrorCode,
): error is OrvanoApiError {
  return (
    error instanceof OrvanoApiError &&
    (code === undefined || error.code === code)
  );
}

/**
 * A create made its row (or rows), but the caller may create and not read, so the answer holds only the IDs (spec
 * 0032, AC-4). The rows exist; a retry with the same idempotency key answers the same. Use `insertId` for tables the
 * caller writes to but cannot read.
 */
export class OrvanoRowHiddenError extends OrvanoError {
  /** Every new row's ID, in input order. */
  readonly ids: readonly string[];
  /** Each answered row: the full row when readable, `{ id }` when hidden, in input order. */
  readonly results: readonly Record<string, unknown>[];

  constructor(
    ids: readonly string[],
    results: readonly Record<string, unknown>[],
  ) {
    super(
      ids.length === 1
        ? `The row ${ids[0] ?? ""} was created, but you may not read it.`
        : "The rows were created, but you may not read some of them.",
      { code: "sdk.row_hidden" },
    );
    this.name = "OrvanoRowHiddenError";
    this.ids = ids;
    this.results = results;
  }
}
