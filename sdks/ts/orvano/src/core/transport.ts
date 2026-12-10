/**
 * The seam between generated code and the hand written core (spec 0015, "The seam"). Every generated method
 * describes its call as one `ApiCall` and hands it to `Transport.request`. Generated code uses nothing else from the
 * core. Change this file only through an amendment to spec 0015: three cores and every template depend on it.
 */

/**
 * One part of a `multipart/form-data` body (spec 0041): a file (a `Blob`; a browser `File` keeps its name), text, or a
 * JSON object, sent as an `application/json` part.
 */
export type FormValue = Blob | string | Readonly<Record<string, unknown>>;

/** One call, as a generated method describes it. */
export type ApiCall = {
  /** The operation ID, such as `project.create`. */
  readonly operation: string;
  readonly method: "GET" | "POST" | "PUT" | "PATCH" | "DELETE";
  /** The path, such as `/v1/projects/prj_...`, with its IDs already encoded. */
  readonly path: string;
  /** Query parameters by wire name. Entries that are `null` or `undefined` are not sent. */
  readonly query?: Readonly<
    Record<string, string | number | boolean | null | undefined>
  >;
  /** Operation header parameters only, by their exact header name. */
  readonly headers?: Readonly<Record<string, string>>;
  /** The JSON body. */
  readonly body?: unknown;
  /** A `multipart/form-data` body, part by part (spec 0041). Entries that are `undefined` are not sent. */
  readonly form?: Readonly<Record<string, FormValue | undefined>>;
  /** `"binary"`: a success answer is the bytes, as a `Blob`, whatever its type (spec 0041). */
  readonly answer?: "json" | "binary";
  /** `false` means the call must work with no credential. */
  readonly authenticated: boolean;
  /** Whether `Orvano-Project` applies. */
  readonly projectScope: "none" | "optional" | "required";
  /** The project of a management call. Wins over the project the transport was built with. */
  readonly project?: string;
  /** The call accepts `Idempotency-Key`: the transport sends the caller's key or makes one. */
  readonly idempotent: boolean;
  /** Send `Orvano-Dry-Run: true` and no idempotency key. */
  readonly dryRun: boolean;
  /** The answer holds a secret: do not log or cache it. */
  readonly secretResponse: boolean;
};

/** Options every call takes. */
export type CallOptions = { readonly signal?: AbortSignal };

/** Options of a call that accepts an idempotency key. */
export type WriteOptions = CallOptions & { readonly idempotencyKey?: string };

/**
 * Sends one call and answers its decoded JSON body (a `Blob` for a binary answer), or `undefined` for a `204` or a `202`. A problem answer becomes the core's
 * error; generated code never sees it.
 */
export interface Transport {
  request<T>(call: ApiCall, options?: WriteOptions): Promise<T>;
}
