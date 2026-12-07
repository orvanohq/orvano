// `createAdminClient`: the server client with a server key, for servers only (spec 0019, AC-14).

import {
  createServerServices,
  type ServerServices,
} from "../generated/server/index.ts";
import { createTransport } from "./create-transport.ts";
import { OrvanoError } from "./errors.ts";
import { isAppRuntime } from "./runtime.ts";

/** The options of `createAdminClient`. */
export type AdminClientOptions = {
  /** The Orvano instance, such as `"https://orvano.example.com"`. */
  readonly url: string | URL;
  /** The project the key belongs to. */
  readonly project: string;
  /** A server key (`orv_sk_...`). Keep it in a secret store, never in app code. */
  readonly apiKey: string;
  readonly fetch?: typeof globalThis.fetch;
  /** Retries after the first attempt of a safe call, 0 to 10. Default 2. */
  readonly retries?: number;
  /** Milliseconds an attempt may take, 0 to 600000, where 0 means none. Default 30000. */
  readonly timeout?: number;
};

/** The message every refusal to run in an app carries. */
export const serverOnlyMessage =
  "orvano/server holds server keys, which never belong in a browser or a mobile app. Use createClient from orvano there, and keep createAdminClient on your server.";

/** Builds a server client with a server key. It keeps no session and stores nothing. */
export function createAdminClient(options: AdminClientOptions): ServerServices {
  if (isAppRuntime()) {
    throw new OrvanoError(serverOnlyMessage);
  }
  if (typeof options.apiKey !== "string" || options.apiKey.trim() === "") {
    throw new TypeError("The apiKey option must be a server key.");
  }

  const authorization = { Authorization: `Bearer ${options.apiKey}` };
  return createServerServices(
    createTransport({
      url: options.url,
      project: options.project,
      fetch: options.fetch,
      retries: options.retries,
      timeout: options.timeout,
      credential: {
        headers: (call) => (call.authenticated ? authorization : {}),
      },
    }),
  );
}
