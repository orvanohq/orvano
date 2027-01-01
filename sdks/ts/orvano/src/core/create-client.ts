// `createClient`: the user client for browsers, React Native and other apps (spec 0019, AC-1 and AC-8 to AC-13).

import {
  createClientServices,
  type ClientServices,
} from "../generated/client/index.ts";
import { createTransport, createTusSender } from "./create-transport.ts";
import type { AnyDatabase, GenericDatabase } from "./db/database.ts";
import { createDb, type DbClient } from "./db/db.ts";
import { emailLinkHandler, type EmailLinkResult } from "./email-link.ts";
import { imageTransformQuery, type ImageTransform } from "./image-transform.ts";
import {
  OAuthVerifiers,
  oauthStarter,
  type OAuthStartResult,
  type StartOAuthOptions,
} from "./oauth.ts";
import {
  checkFetch,
  checkProject,
  checkRetries,
  checkTimeout,
  checkUrl,
  checkWebSocket,
} from "./options.ts";
import {
  createRealtime,
  type OrvanoRealtime,
  type WebSocketConstructor,
} from "./realtime/realtime.ts";
import { withResumableUpload, type WithResumableUpload } from "./resumable.ts";
import { SessionManager, type OrvanoSession } from "./session.ts";
import { defaultStore, memoryStore, type SessionStore } from "./store.ts";

/** The options of `createClient`. */
export type ClientOptions = {
  /** The Orvano instance, such as `"https://orvano.example.com"`, or `"/"` for the page's own origin. */
  readonly url: string | URL;
  /** The project the app belongs to, such as `"prj_01hzy..."`. */
  readonly project: string;
  /** Where the session lives. Default `localStorage` in a browser page, else memory; `null` for memory only. */
  readonly storage?: SessionStore | null;
  readonly fetch?: typeof globalThis.fetch;
  /** Retries after the first attempt of a safe call, 0 to 10. Default 2. */
  readonly retries?: number;
  /** Milliseconds an attempt may take, 0 to 600000, where 0 means none. Default 30000. */
  readonly timeout?: number;
  /** The WebSocket class for `realtime` (spec 0048). Default `globalThis.WebSocket`. */
  readonly webSocket?: WebSocketConstructor;
};

/**
 * A user client: every client service, the session helpers, and `db`, the query builder typed by `D` (the `Database`
 * type `orvano types --lang ts` writes; spec 0036).
 */
export type OrvanoClient<D extends GenericDatabase = AnyDatabase> = Omit<
  ClientServices,
  "file"
> & {
  /** Files; `upload` sends a file above 10 MiB in resumable chunks (spec 0045). */
  readonly file: WithResumableUpload<ClientServices["file"]>;
  /** Chained, typed queries on the project's tables: `db.from("posts").eq("published", true)`. */
  readonly db: DbClient<D>;
  /** The signed in user's session on this device. */
  readonly session: OrvanoSession;
  /**
   * Live channels as the signed in user (or a guest), over one socket that reconnects and resumes on its own
   * (spec 0048). It follows sign in, sign out and every refresh of the session.
   */
  readonly realtime: OrvanoRealtime;
  /**
   * Starts a Google or Apple sign in (spec 0022): keeps a PKCE verifier in `storage`, asks Orvano for the provider's
   * address and, in a browser page, goes there. The provider sends the browser back to `redirectUrl`, which calls
   * `handleEmailLink` to finish. A second start replaces the first one's verifier.
   */
  readonly startOAuth: (
    options: StartOAuthOptions,
  ) => Promise<OAuthStartResult>;
  /**
   * Handles an Orvano email link or sign in landing (default: the page's own address): verifies an email, signs in
   * with a magic link or a Google or Apple sign in, or answers a reset token. Answers `null` when the address holds
   * no link.
   */
  readonly handleEmailLink: (
    url?: string | URL,
  ) => Promise<EmailLinkResult | null>;
  /**
   * The plain link to a file in a public bucket (spec 0043), such as for an `<img src>`: anyone may fetch it with no
   * credential while the bucket is public. It only builds the address and sends nothing. For a file in a private
   * bucket, sign a link with `file.signUrl` instead. With a `transform` (spec 0049) the link serves a resized or
   * converted copy of an image, such as `{ width: 200, height: 200, format: "webp" }` for a square WebP thumbnail.
   */
  readonly publicFileUrl: (
    bucket: string,
    fileId: string,
    transform?: ImageTransform,
  ) => string;
  /** Closes `realtime` and removes the `storage` listener and every `onChange` listener. */
  readonly dispose: () => void;
};

/** Builds a user client. It sends nothing until you call a method. */
export function createClient<D extends GenericDatabase = AnyDatabase>(
  options: ClientOptions,
): OrvanoClient<D> {
  const base = checkUrl(options.url);
  // Once, so a `URL` object the app changes later changes no address.
  const url = String(options.url);
  const project = checkProject(options.project);
  const fetchFn = checkFetch(options.fetch);
  const retries = checkRetries(options.retries);
  const timeout = checkTimeout(options.timeout);
  const webSocket = checkWebSocket(options.webSocket);

  let store: SessionStore;
  let watchOtherTabs = false;
  if (options.storage === undefined) {
    const found = defaultStore();
    store = found.store;
    watchOtherTabs = found.isLocalStorage;
  } else if (options.storage === null) {
    store = memoryStore();
  } else if (
    typeof options.storage.getItem === "function" &&
    typeof options.storage.setItem === "function" &&
    typeof options.storage.removeItem === "function"
  ) {
    store = options.storage;
  } else {
    throw new TypeError(
      "The storage option must have getItem, setItem and removeItem, or be null.",
    );
  }

  const session = new SessionManager({
    project,
    store,
    watchOtherTabs,
    refreshTransport: (attemptTimeout) =>
      createTransport({
        url,
        project,
        fetch: fetchFn,
        retries: 0,
        timeout:
          timeout === 0 ? attemptTimeout : Math.min(timeout, attemptTimeout),
      }),
  });

  const transport = createTransport({
    url,
    project,
    fetch: fetchFn,
    retries,
    timeout,
    credential: session,
  });
  const services = createClientServices(transport);
  // A user with no session uploads in one request: a resumable upload needs a caller it can be bound to.
  const file = withResumableUpload(services.file, {
    send: createTusSender({
      url,
      project,
      fetch: fetchFn,
      credential: session,
    }),
    timeout,
    routes: "client",
    eligible: async () => (await session.get()) !== null,
    get: (bucket, uploadId, options) =>
      services.upload.get(bucket, uploadId, options),
  });
  const verifiers = new OAuthVerifiers(store, project);
  const realtime = createRealtime({
    base,
    project,
    auth: session.realtimeAuth(),
    webSocket,
  });

  return {
    ...services,
    file,
    db: createDb<D>(services.row),
    session: {
      get: () => session.get(),
      getAccessToken: (callOptions) => session.getAccessToken(callOptions),
      onChange: (listener) => session.onChange(listener),
      clear: () => session.clear(),
    },
    startOAuth: oauthStarter(services.auth, verifiers),
    realtime,
    handleEmailLink: emailLinkHandler(services.auth, verifiers),
    publicFileUrl: (bucket, fileId, transform) => {
      const query = imageTransformQuery(transform);
      const path = `${base}/v1/storage/files/${project}/${encodeURIComponent(bucket)}/${encodeURIComponent(fileId)}`;
      return query === "" ? path : `${path}?${query}`;
    },
    dispose: () => {
      realtime.close();
      session.dispose();
    },
  };
}
