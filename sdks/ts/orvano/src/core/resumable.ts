// Resumable uploads over tus 1.0.0 (spec 0045, AC-20): when `file.upload` switches to tus, the chunk loop, and the
// retry and resume rules. The tus requests go through `createTusSender`, never through the `Transport` seam.

import {
  isUserChanged,
  maxRetryAfterSeconds,
  sleep,
  type TusAnswer,
  type TusRequest,
  type TusSender,
} from "./create-transport.ts";
import { OrvanoApiError, OrvanoError, OrvanoNetworkError } from "./errors.ts";
import type { WriteOptions } from "./transport.ts";

/** When `file.upload` uses tus: `"auto"` above 10 MiB, `"always"`, or `"never"` (one request). */
export type ResumableMode = "auto" | "always" | "never";

/** How far an upload got, in bytes. */
export type UploadProgress = { readonly sent: number; readonly total: number };

/** The options of `file.upload`: the call's own, plus how a large file is sent (spec 0045). */
export type UploadOptions = WriteOptions & {
  /** `"auto"` (the default) sends a file above 10 MiB in chunks that resume after a dropped connection. */
  readonly resumable?: ResumableMode;
  /** Bytes per chunk, 256 KiB to 100 MiB. Default 8 MiB. */
  readonly chunkSize?: number;
  /** Called after each chunk Orvano stored. */
  readonly onProgress?: (progress: UploadProgress) => void;
  /** Called once with the upload's address, to keep and pass back as `uploadUrl` (for example after a page reload). */
  readonly onUploadCreated?: (uploadUrl: string) => void;
  /** Continue the upload made earlier at this address, when it is still open for a file of this size. */
  readonly uploadUrl?: string;
};

/** Files above this size go over tus in `"auto"` mode: 10 MiB. */
export const resumableThreshold = 10 * 1024 * 1024;

/** The default chunk: 8 MiB. */
export const defaultChunkSize = 8 * 1024 * 1024;

const minChunkSize = 256 * 1024;
const maxChunkSize = 100 * 1024 * 1024;

/** The waits, in seconds, between attempts after a failure; they start over after any progress. */
export const resumeWaits = [0, 1, 3, 5, 10, 20] as const;

/** The form `file.upload` takes. */
export type UploadForm = {
  readonly file: Blob;
  readonly name?: string;
  readonly metadata?: Readonly<Record<string, unknown>>;
  readonly owner_id?: string;
};

/** The upload as `upload.get` answers it, as far as this loop reads it. */
export type UploadState<F> = { readonly file: F | null };

/** What the loop needs from the client it runs in. */
export type ResumableDeps<F> = {
  readonly send: TusSender;
  /** `upload.get` (or `bucket_upload.get`) for an upload ID. */
  readonly get: (
    uploadId: string,
    signal: AbortSignal | undefined,
  ) => Promise<UploadState<F>>;
  /** The client's attempt timeout in milliseconds, 0 for none. */
  readonly timeout: number;
  /** The route set's uploads path for the bucket, such as `/v1/storage/photos/uploads`. */
  readonly uploadsPath: string;
  /** The project of a management call. */
  readonly project?: string;
  /** The operation prefix: `upload` or `bucket_upload`. */
  readonly prefix: string;
  /** Waits between attempts; tests replace it. */
  readonly wait?: (ms: number, signal?: AbortSignal) => Promise<void>;
};

/** Whether `file.upload` sends this file over tus. */
export function useTus(
  size: number,
  options: UploadOptions | undefined,
  eligible: boolean,
): boolean {
  const mode: string = options?.resumable ?? "auto";
  // Checked at run time too, for callers in plain JavaScript.
  if (mode !== "auto" && mode !== "always" && mode !== "never") {
    throw new TypeError(
      'The resumable option must be "auto", "always" or "never".',
    );
  }
  if (mode === "never") {
    return false;
  }
  if (mode === "always") {
    return true;
  }
  return eligible && size > resumableThreshold;
}

/** Checks the chunk size option and answers the chunk size. */
export function chunkSizeOf(options: UploadOptions | undefined): number {
  const size = options?.chunkSize ?? defaultChunkSize;
  if (!Number.isInteger(size) || size < minChunkSize || size > maxChunkSize) {
    throw new TypeError(
      "The chunkSize option must be a whole number of bytes from 256 KiB to 100 MiB.",
    );
  }
  return size;
}

/** The `Upload-Metadata` value: each key with its value in base64 (spec 0045, AC-3). */
export function uploadMetadata(
  pairs: Record<string, string | undefined>,
): string {
  const parts: string[] = [];
  for (const [key, value] of Object.entries(pairs)) {
    if (value !== undefined) {
      parts.push(`${key} ${base64(value)}`);
    }
  }
  return parts.join(",");
}

function base64(text: string): string {
  const bytes = new TextEncoder().encode(text);
  let binary = "";
  for (const byte of bytes) {
    binary += String.fromCharCode(byte);
  }
  return btoa(binary);
}

/** Whether a failed tus request is worth asking `HEAD` and going on (AC-20). */
export function isResumable(error: unknown): boolean {
  if (error instanceof OrvanoNetworkError) {
    return true;
  }
  if (!(error instanceof OrvanoApiError)) {
    return false;
  }
  if (error.status >= 500) {
    return error.status !== 501;
  }
  return (
    error.status === 423 ||
    error.status === 429 ||
    (error.status === 409 && error.code === "storage.upload_offset_mismatch")
  );
}

/**
 * Sends `form.file` over tus and answers the file it became. A dropped connection, a timeout, a `5xx`, a `409` offset
 * mismatch, a `423` or a `429` asks `HEAD` and continues from the stored offset; other refusals throw.
 */
export async function resumableUpload<F>(
  deps: ResumableDeps<F>,
  form: UploadForm,
  options: UploadOptions | undefined,
): Promise<F> {
  const signal = options?.signal;
  signal?.throwIfAborted();
  const file = form.file;
  const total = file.size;
  const chunk = chunkSizeOf(options);
  const wait = deps.wait ?? sleep;
  const operation = (name: string) => `${deps.prefix}.${name}`;
  // Every request carries it, so all of them go out as the user who started the upload.
  const upload = {};

  // A chunk may take the client's timeout or its size at 32 KiB per second, whichever is longer; the last one adds
  // the file's size at 50 MiB per second for the finish's hash.
  const chunkTimeout = (bytes: number, last: boolean) => {
    if (deps.timeout === 0) {
      return 0;
    }
    const sending = Math.max(deps.timeout, (bytes / (32 * 1024)) * 1000);
    return Math.ceil(
      last ? sending + (total / (50 * 1024 * 1024)) * 1000 : sending,
    );
  };

  const offsetOf = (answer: TusAnswer): number => {
    const value = answer.headers.get("Upload-Offset");
    const offset = value === null ? Number.NaN : Number(value);
    if (!Number.isSafeInteger(offset) || offset < 0 || offset > total) {
      throw new OrvanoError(
        `Orvano answered ${operation("append")} with no usable Upload-Offset.`,
      );
    }
    return offset;
  };

  // Waits before the next try after `error`, the `attempt`th in a row (from 0), or throws it when it is not worth one.
  const pause = async (error: unknown, attempt: number): Promise<void> => {
    if (!isResumable(error) || attempt >= resumeWaits.length) {
      throw error;
    }
    const retryAfter =
      error instanceof OrvanoApiError ? error.retryAfter : null;
    if (retryAfter !== null && retryAfter > maxRetryAfterSeconds) {
      throw error;
    }
    await wait(
      Math.max(resumeWaits[attempt] ?? 20, retryAfter ?? 0) * 1000,
      signal,
    );
  };

  // The first request of an upload has no offset to ask for, so it is simply sent again after the same waits. A
  // create that was stored but not answered leaves an upload that expires unused (AC-16).
  const first = async (send: () => Promise<TusAnswer>): Promise<TusAnswer> => {
    let failed: unknown;
    for (let attempt = 0; ; attempt++) {
      try {
        return await send();
      } catch (error) {
        signal?.throwIfAborted();
        if (isUserChanged(error)) {
          throw failed ?? error;
        }
        failed = error;
        await pause(error, attempt);
      }
    }
  };

  const create = async (): Promise<string> => {
    // A browser File keeps its name, as in the one request upload; a bare Blob is "blob", as FormData names it.
    const fileName: unknown = (file as { name?: unknown }).name;
    const name =
      form.name ?? (typeof fileName === "string" ? fileName : "blob");
    const request: TusRequest = {
      operation: operation("create"),
      method: "POST",
      path: deps.uploadsPath,
      project: deps.project,
      upload,
      headers: {
        "Upload-Length": String(total),
        "Upload-Metadata": uploadMetadata({
          name,
          filetype: file.type === "" ? undefined : file.type,
          metadata:
            form.metadata === undefined
              ? undefined
              : JSON.stringify(form.metadata),
          owner_id: form.owner_id,
        }),
      },
      timeout: deps.timeout,
      signal,
    };
    const answer = await first(() => deps.send(request));
    const location = answer.headers.get("Location");
    if (location === null || !location.startsWith(`${deps.uploadsPath}/`)) {
      throw new OrvanoError(
        `Orvano answered ${operation("create")} with no upload address.`,
      );
    }
    options?.onUploadCreated?.(location);
    return location;
  };

  const head = (location: string) =>
    deps.send({
      operation: operation("head"),
      method: "HEAD",
      path: location,
      project: deps.project,
      upload,
      headers: {},
      timeout: deps.timeout,
      signal,
    });

  // Continue an earlier upload only when it is this route set's and bucket's, and HEAD finds it open for this size.
  let location: string | undefined;
  let offset = 0;
  let finished = false;
  const earlier = options?.uploadUrl;
  if (
    earlier !== undefined &&
    /^upl_[0-9a-z]+$/.test(earlier.slice(deps.uploadsPath.length + 1)) &&
    earlier.startsWith(`${deps.uploadsPath}/`)
  ) {
    try {
      const found = await first(() => head(earlier));
      if (found.headers.get("Upload-Length") === String(total)) {
        location = earlier;
        offset = offsetOf(found);
        finished =
          found.headers.get("Orvano-File-Id") !== null || offset === total;
      }
    } catch (error) {
      if (!(error instanceof OrvanoApiError && error.status === 404)) {
        throw error;
      }
    }
  }
  location ??= await create();
  if (!finished) {
    options?.onProgress?.({ sent: offset, total });
  }

  let attempt = 0;
  let restarted = false;
  while (!finished) {
    const end = Math.min(total, offset + chunk);
    let failed: unknown;
    try {
      const answer = await deps.send({
        operation: operation("append"),
        method: "PATCH",
        path: location,
        project: deps.project,
        upload,
        headers: { "Upload-Offset": String(offset) },
        body: file.slice(offset, end),
        timeout: chunkTimeout(end - offset, end === total),
        signal,
      });
      const reached = offsetOf(answer);
      finished =
        answer.headers.get("Orvano-File-Id") !== null || reached === total;
      if (reached > offset) {
        attempt = 0;
      }
      offset = reached;
      options?.onProgress?.({ sent: offset, total });
      continue;
    } catch (error) {
      signal?.throwIfAborted();
      if (
        error instanceof OrvanoApiError &&
        error.code === "storage.upload_finished"
      ) {
        break;
      }
      failed = error;
      await pause(error, attempt);
      attempt++;
    }

    // Ask where the upload stands, and go on from there.
    try {
      const found = await head(location);
      const reached = offsetOf(found);
      if (reached > offset) {
        // Part of the chunk arrived before the connection dropped: that is progress too.
        attempt = 0;
      }
      offset = reached;
      finished =
        found.headers.get("Orvano-File-Id") !== null || offset === total;
    } catch (error) {
      signal?.throwIfAborted();
      if (isUserChanged(error)) {
        throw failed;
      }
      if (
        error instanceof OrvanoApiError &&
        error.status === 404 &&
        !restarted
      ) {
        // Gone (expired, or its bytes were lost): start again from the first byte, once.
        restarted = true;
        location = await create();
        offset = 0;
        continue;
      }
      if (!isResumable(error) || attempt >= resumeWaits.length) {
        throw error;
      }
    }
  }

  const uploadId = location.slice(location.lastIndexOf("/") + 1);
  const done = await deps.get(uploadId, signal);
  if (done.file === null) {
    throw new OrvanoError(
      "The upload finished, but its file was deleted before it could be read.",
    );
  }
  if (offset !== total) {
    options?.onProgress?.({ sent: total, total });
  }
  return done.file;
}

/** The resumable options, added to whatever options a generated `upload` takes (spec 0045). */
export type ResumableOptions = Omit<UploadOptions, keyof WriteOptions>;

/** A file service whose `upload` also takes the resumable options (spec 0045). */
export type WithResumableUpload<S> = S extends {
  upload(bucket: string, body: infer B, options: infer O): Promise<infer F>;
}
  ? Omit<S, "upload"> & {
      /**
       * Upload a file. Above 10 MiB (or with `resumable: "always"`) it goes in chunks over tus and resumes after a
       * dropped connection with no app code; else in one multipart request.
       */
      upload(
        bucket: string,
        body: B,
        ...options: undefined extends O
          ? [options?: O & ResumableOptions]
          : [options: O & ResumableOptions]
      ): Promise<F>;
    }
  : never;

/** Where a route set keeps its uploads: `upload.*` under `/v1/storage/{bucket}`, `bucket_upload.*` under `/v1/storage/buckets/{bucket}`. */
export type UploadRoutes = "client" | "management";

/** What `withResumableUpload` needs besides the service. */
export type ResumableSetup<F> = {
  readonly send: TusSender;
  /** The client's attempt timeout in milliseconds, 0 for none. */
  readonly timeout: number;
  readonly routes: UploadRoutes;
  /** Whether the caller may make a resumable upload (a guest may not). */
  readonly eligible: () => boolean | Promise<boolean>;
  /** `upload.get` or `bucket_upload.get`. */
  readonly get: (
    bucket: string,
    uploadId: string,
    options: { signal?: AbortSignal; project?: string },
  ) => Promise<UploadState<F>>;
};

/**
 * Gives a file service the resumable `upload` (spec 0045, AC-20): the generated one stays behind it for files sent in
 * one request, and a file above the threshold goes over tus with `setup.send`.
 */
export function withResumableUpload<
  F,
  S extends {
    upload(bucket: string, body: UploadForm, options: never): Promise<F>;
  },
>(service: S, setup: ResumableSetup<F>): WithResumableUpload<S> {
  const oneRequest = service.upload.bind(service);
  const upload = async (
    bucket: string,
    body: UploadForm,
    options?: UploadOptions & { readonly project?: string },
  ): Promise<F> => {
    const big = body.file.size > resumableThreshold;
    if (!useTus(body.file.size, options, big && (await setup.eligible()))) {
      return oneRequest(bucket, body, oneRequestOptions(options) as never);
    }
    const project = options?.project;
    const base =
      setup.routes === "client" ? "/v1/storage/" : "/v1/storage/buckets/";
    return resumableUpload<F>(
      {
        send: setup.send,
        timeout: setup.timeout,
        uploadsPath: `${base}${encodeURIComponent(bucket)}/uploads`,
        project,
        prefix: setup.routes === "client" ? "upload" : "bucket_upload",
        get: (uploadId, signal) =>
          setup.get(bucket, uploadId, { signal, project }),
      },
      body,
      options,
    );
  };
  Object.defineProperty(service, "upload", {
    value: upload,
    enumerable: false,
    writable: false,
  });
  return service as unknown as WithResumableUpload<S>;
}

/** The names of the resumable options, which the one request upload does not take. */
const resumableKeys = new Set([
  "resumable",
  "chunkSize",
  "onProgress",
  "onUploadCreated",
  "uploadUrl",
]);

/** The options the one request upload takes: the caller's, less the resumable ones. */
function oneRequestOptions(options: object | undefined): object | undefined {
  if (options === undefined) {
    return undefined;
  }
  return Object.fromEntries(
    Object.entries(options).filter(([key]) => !resumableKeys.has(key)),
  );
}
