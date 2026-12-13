import {
  createManagementServices,
  type ProjectId,
  type StoredFile,
} from "@orvano/management";
import {
  createTransport,
  createTusSender,
  EmailUnsubscribeService,
  withResumableUpload,
  type ApiCall,
  type Transport,
  type TransportOptions,
  type TusSender,
  type WriteOptions,
} from "orvano";

import { currentCsrfToken, noticeFailure } from "./client";

/** The methods that change something, and so carry `Orvano-Csrf` (spec 0010). */
const changes = new Set<ApiCall["method"]>(["POST", "PATCH", "DELETE"]);

/**
 * The SDK transport on the page's own origin with the session cookie (spec 0019, AC-18). It never retries by itself
 * (spec 0010), and it sends `Orvano-Csrf` on every change, anonymous ones included, once a session read gave a token.
 */
export const transportOptions: TransportOptions = {
  url: "/",
  credentials: "same-origin",
  retries: 0,
  credential: {
    headers(call) {
      const token = currentCsrfToken();
      return changes.has(call.method) && token ? { "Orvano-Csrf": token } : {};
    },
  },
};

/**
 * The console's `Transport`: the SDK transport, plus the signed out and access changed handlers on every failed
 * call before its error is rethrown.
 */
function wrap(base: Transport): Transport {
  return {
    async request<T>(call: ApiCall, options?: WriteOptions): Promise<T> {
      try {
        return await base.request<T>(call, options);
      } catch (error) {
        noticeFailure(error);
        throw error;
      }
    },
  };
}

const transport = wrap(createTransport(transportOptions));

/** The management services on the console transport. Every console call goes through them. */
export const management = createManagementServices(transport);

/**
 * The management services on a second transport that waits up to 10 minutes (spec 0068, AC-17), for the two calls
 * that may run past the default 30 seconds: a function zip upload (`function_build.create`) and a member's test call
 * (`function.test_invoke`, up to a function's 5 minute timeout). Every other call uses `management`.
 */
export const longCalls = createManagementServices(
  wrap(createTransport({ ...transportOptions, timeout: 600_000 })),
);

/**
 * The anonymous unsubscribe link operations (spec 0054, AC-19), the one `client` group the console calls: the
 * unsubscribe page reads and confirms a topic email's link on the console transport, with no session needed.
 */
export const emailUnsubscribe = new EmailUnsubscribeService(transport);

const tus = createTusSender(transportOptions);

/**
 * The console's tus sender (spec 0052, AC-15): the SDK's, on the same settings, so `Orvano-Csrf` rides on every tus
 * change, with each failure through `noticeFailure` like every other console call. Uploads and cancels use it.
 */
export const tusSend: TusSender = async (request) => {
  try {
    return await tus(request);
  } catch (error) {
    noticeFailure(error);
    throw error;
  }
};

/**
 * `bucketFile.upload` with the resumable options (spec 0045, AC-20): above 10 MiB it goes over `tusSend` in chunks,
 * else in one request through the console transport. Its own services object, since the wrapper replaces `upload`.
 */
export const uploads = withResumableUpload<
  StoredFile,
  ReturnType<typeof createManagementServices>["bucketFile"]
>(createManagementServices(transport).bucketFile, {
  send: tusSend,
  timeout: transportOptions.timeout ?? 30_000,
  routes: "management",
  eligible: () => true,
  get: (bucket, uploadId, call) =>
    management.bucketUpload.get(bucket, uploadId, {
      signal: call.signal,
      project: call.project as ProjectId,
    }),
});
