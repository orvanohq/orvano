// `createAdminClient`: the server client with a server key or an agent token, for servers only (spec 0019, AC-14;
// spec 0033, AC-24).

import {
  createServerServices,
  type ServerServices,
} from "../generated/server/index.ts";
import { createTransport, createTusSender } from "./create-transport.ts";
import type { AnyDatabase, GenericDatabase } from "./db/database.ts";
import { createDb, type DbClient } from "./db/db.ts";
import { OrvanoError } from "./errors.ts";
import {
  checkProject,
  checkTimeout,
  checkUrl,
  checkWebSocket,
} from "./options.ts";
import { fixedAuth } from "./realtime/auth.ts";
import {
  createRealtime,
  type OrvanoRealtime,
  type WebSocketConstructor,
} from "./realtime/realtime.ts";
import { withResumableUpload, type WithResumableUpload } from "./resumable.ts";
import { isAppRuntime } from "./runtime.ts";

/** The options of `createAdminClient`: exactly one of `apiKey` and `agentToken`. */
export type AdminClientOptions = AdminClientBaseOptions &
  (
    | {
        /** A server key (`ork_...`). Keep it in a secret store, never in app code. */
        readonly apiKey: string;
        readonly agentToken?: undefined;
      }
    | {
        /** An agent token (`ora_...`) a person issued for this project. Keep it in a secret store, never in app code. */
        readonly agentToken: string;
        readonly apiKey?: undefined;
      }
  );

/** The options every admin client takes, whatever its credential. */
export type AdminClientBaseOptions = {
  /** The Orvano instance, such as `"https://orvano.example.com"`. */
  readonly url: string | URL;
  /** The project the key or agent token belongs to. */
  readonly project: string;
  readonly fetch?: typeof globalThis.fetch;
  /** Retries after the first attempt of a safe call, 0 to 10. Default 2. */
  readonly retries?: number;
  /** Milliseconds an attempt may take, 0 to 600000, where 0 means none. Default 30000. */
  readonly timeout?: number;
  /** The WebSocket class for `realtime` (spec 0048). Default `globalThis.WebSocket`; on Node 20 pass `ws`. */
  readonly webSocket?: WebSocketConstructor;
};

/** The message every refusal to run in an app carries. */
export const serverOnlyMessage =
  "orvano/server holds server keys, which never belong in a browser or a mobile app. Use createClient from orvano there, and keep createAdminClient on your server.";

/** The form of an agent token: `ora_` and 48 Crockford base32 characters (spec 0033). */
const agentTokenPattern = /^ora_[0-9a-hjkmnp-tv-z]{48}$/;

/** Builds a server client with a server key or an agent token. It keeps no session and stores nothing. */
/** A server client: every server service, and `db`, the query builder typed by `D` (spec 0036). */
export type AdminClient<D extends GenericDatabase = AnyDatabase> = Omit<
  ServerServices,
  "file"
> & {
  /** Files; `upload` sends a file above 10 MiB in resumable chunks (spec 0045). */
  readonly file: WithResumableUpload<ServerServices["file"]>;
  /** Chained, typed queries on the project's tables, with the key's or agent's access. */
  readonly db: DbClient<D>;
  /** Live channels with the key's or agent's access, over one socket that reconnects and resumes (spec 0048). */
  readonly realtime: OrvanoRealtime;
};

export function createAdminClient<D extends GenericDatabase = AnyDatabase>(
  options: AdminClientOptions,
): AdminClient<D> {
  if (isAppRuntime()) {
    throw new OrvanoError(serverOnlyMessage);
  }
  const { apiKey, agentToken } = options as {
    apiKey?: unknown;
    agentToken?: unknown;
  };
  if ((apiKey === undefined) === (agentToken === undefined)) {
    throw new TypeError(
      "Pass exactly one of the apiKey and agentToken options.",
    );
  }
  let secret: string;
  if (agentToken !== undefined) {
    // The message never repeats the value: it may be a secret pasted in the wrong place.
    if (typeof agentToken !== "string" || !agentTokenPattern.test(agentToken)) {
      throw new TypeError(
        "The agentToken option must be an agent token (ora_…).",
      );
    }
    secret = agentToken;
  } else {
    if (typeof apiKey !== "string" || apiKey.trim() === "") {
      throw new TypeError("The apiKey option must be a server key.");
    }
    secret = apiKey;
  }

  const authorization = { Authorization: `Bearer ${secret}` };
  const credential = {
    headers: (call: { readonly authenticated: boolean }) =>
      call.authenticated ? authorization : {},
  };
  const services = createServerServices(
    createTransport({
      url: options.url,
      project: options.project,
      fetch: options.fetch,
      retries: options.retries,
      timeout: options.timeout,
      credential,
    }),
  );
  const file = withResumableUpload(services.file, {
    send: createTusSender({
      url: options.url,
      project: options.project,
      fetch: options.fetch,
      credential,
    }),
    timeout: checkTimeout(options.timeout),
    routes: "client",
    eligible: () => true,
    get: (bucket, uploadId, options) =>
      services.upload.get(bucket, uploadId, options),
  });
  const realtime = createRealtime({
    base: checkUrl(options.url),
    project: checkProject(options.project),
    auth: fixedAuth(secret),
    webSocket: checkWebSocket(options.webSocket),
  });
  return { ...services, file, db: createDb<D>(services.row), realtime };
}
