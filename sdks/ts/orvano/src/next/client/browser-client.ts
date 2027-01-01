// The browser client of a Next.js app (spec 0023, AC-13 to AC-15): an access token in memory, fetched on demand from
// the app's token route, and no sign in or sign out on the browser. It imports nothing from Next's server modules.

import type { AnyDatabase, GenericDatabase } from "../../core/db/database.ts";
import { createDb, type DbClient } from "../../core/db/db.ts";
import {
  createClientServices,
  type ClientServices,
} from "../../generated/client/index.ts";
import type { User, UserSession } from "../../generated/client/models.ts";
import {
  createTransport,
  userChanged,
  type Credential,
} from "../../core/create-transport.ts";
import {
  OrvanoApiError,
  OrvanoError,
  OrvanoNetworkError,
} from "../../core/errors.ts";
import { parseRetryAfter } from "../../core/create-transport.ts";
import { checkUrl } from "../../core/options.ts";
import type { RealtimeAuth } from "../../core/realtime/auth.ts";
import {
  createRealtime,
  type OrvanoRealtime,
} from "../../core/realtime/realtime.ts";
import { isBrowserPage } from "../../core/runtime.ts";
import { isTokenBody, sessionOperations } from "../../core/session.ts";
import type { ApiCall } from "../../core/transport.ts";

/** The browser's session state. */
export type BrowserSessionState =
  | { readonly status: "loading"; readonly user: null; readonly session: null }
  | {
      readonly status: "signed_in";
      readonly user: User;
      readonly session: UserSession;
    }
  | {
      readonly status: "signed_out";
      readonly user: null;
      readonly session: null;
    };

/** A change of the browser's session. */
export type BrowserSessionEvent =
  | {
      readonly type: "signed_in" | "refreshed";
      readonly user: User;
      readonly session: UserSession;
    }
  | {
      readonly type: "signed_out";
      readonly user: null;
      readonly session: null;
    };

/** The session helpers of the browser client. */
export interface BrowserSession {
  /** The signed in user and session, or `null`. */
  get(): { readonly user: User; readonly session: UserSession } | null;
  /** An access token with at least 60 seconds left, fetched from the token route when needed, or `null`. */
  getAccessToken(): Promise<string | null>;
  /** Calls `listener` on every change; answers a function that removes it. */
  onChange(listener: (event: BrowserSessionEvent) => void): () => void;
  /** Asks the token route again, for example after a Server Action that does not navigate. */
  refresh(): Promise<BrowserSessionState>;
  /** Signs out through the sign out route and clears memory. Call `router.refresh()` afterwards. */
  signOut(options?: { readonly everywhere?: boolean }): Promise<void>;
}

/** The browser client `useOrvano()` answers. */
export type BrowserClient<D extends GenericDatabase = AnyDatabase> =
  ClientServices & {
    /** Chained, typed queries on the project's tables as the signed in user (spec 0036). */
    readonly db: DbClient<D>;
    readonly session: BrowserSession;
    /**
     * Live channels as the signed in user (or a guest), over one socket that reconnects and resumes on its own
     * (spec 0048). It opens channels only in a browser page: use it in an effect, or through the hooks.
     */
    readonly realtime: OrvanoRealtime;
  };

/** What the client provider makes a browser client from. */
export type BrowserClientConfig = {
  readonly url: string;
  readonly project: string;
  readonly apiPath: string;
  readonly fetch?: typeof globalThis.fetch;
};

/** The browser client and the hooks the provider drives it with. */
export type BrowserClientHandle = {
  readonly client: BrowserClient;
  readonly subscribe: (onStoreChange: () => void) => () => void;
  readonly getSnapshot: () => BrowserSessionState;
  /** Milliseconds since the epoch of the last token answer, or 0. */
  readonly lastAnswerAt: () => number;
  /**
   * Asks the token route, never throwing; for revalidation. With `afterInFlight`, a fetch already running is not
   * enough: a new one starts once it ends, since it may have left before a Server Action set the cookies.
   */
  readonly revalidate: (afterInFlight?: boolean) => void;
};

const loading: BrowserSessionState = {
  status: "loading",
  user: null,
  session: null,
};
const signedOutState: BrowserSessionState = {
  status: "signed_out",
  user: null,
  session: null,
};

const marginMs = 60_000;
const routeTimeoutMs = 10_000;

const serverOnly =
  "In a Next.js app, sign in and sign out run on the server: call them in a Server Action with createServerClient() from orvano/next, or sign out with session.signOut().";
const browserOnly =
  "The browser client sends nothing while the page renders on the server: call it from an effect or an event handler, or use createServerClient() from orvano/next on the server.";

const refused: ReadonlySet<string> = new Set([
  sessionOperations.refresh,
  sessionOperations.endSession,
  sessionOperations.endSessions,
]);

type Held = {
  readonly accessToken: string;
  readonly expiresAtLocal: number;
  readonly userId: string;
};

type TokenAnswer =
  | {
      readonly access_token: string;
      readonly expires_in: number;
      readonly user: User;
      readonly session: UserSession;
    }
  | { readonly access_token: null };

/** Makes the one browser client of an app. Nothing is sent until a call or the provider's first revalidation. */
export function createBrowserClient(
  config: BrowserClientConfig,
): BrowserClientHandle {
  const fetchFn =
    config.fetch ?? ((input, init) => globalThis.fetch(input, init));
  const listeners = new Set<(event: BrowserSessionEvent) => void>();
  const subscribers = new Set<() => void>();

  let state: BrowserSessionState = loading;
  let held: Held | null = null;
  let answeredAt = 0;
  // Bumped by sign out, so a token answer that was in flight does not sign the browser back in.
  let generation = 0;
  let inFlight: Promise<void> | null = null;

  const setState = (
    next: BrowserSessionState,
    event: BrowserSessionEvent | null,
  ) => {
    state = next;
    for (const notify of subscribers) {
      notify();
    }
    if (event !== null) {
      for (const listener of [...listeners]) {
        try {
          listener(event);
        } catch (error) {
          // The app's error still surfaces, but never stops the other listeners or the call that caused the event.
          queueMicrotask(() => {
            throw error;
          });
        }
      }
    }
  };

  const signOutLocally = () => {
    held = null;
    if (state.status !== "signed_out") {
      setState(signedOutState, {
        type: "signed_out",
        user: null,
        session: null,
      });
    }
  };

  const route = async (
    action: "token" | "sign-out",
    body: string | undefined,
  ): Promise<Response> => {
    if (!isBrowserPage()) {
      throw new OrvanoError(browserOnly, { code: "sdk.browser_only" });
    }
    const operation = `sdk.${action}`;
    let response: Response;
    try {
      response = await fetchFn(`${config.apiPath}/${action}`, {
        method: "POST",
        credentials: "same-origin",
        cache: "no-store",
        headers:
          body === undefined
            ? { Accept: "application/json" }
            : {
                Accept: "application/json",
                "Content-Type": "application/json",
              },
        ...(body === undefined ? {} : { body }),
        signal: AbortSignal.timeout(routeTimeoutMs),
      });
    } catch (error) {
      const timedOut =
        error instanceof DOMException && error.name === "TimeoutError";
      throw new OrvanoNetworkError(operation, timedOut, error);
    }
    if (!response.ok) {
      throw await routeError(response, operation);
    }
    return response;
  };

  const fetchToken = (): Promise<void> => {
    if (inFlight !== null) {
      return inFlight;
    }
    const started = generation;
    const call: Promise<void> = (async () => {
      const response = await route("token", undefined);
      let answer: TokenAnswer;
      try {
        answer = (await response.json()) as TokenAnswer;
      } catch (error) {
        throw new OrvanoNetworkError("sdk.token", false, error);
      }
      if (started !== generation) {
        return;
      }
      answeredAt = Date.now();
      if (answer.access_token === null) {
        signOutLocally();
        return;
      }
      held = {
        accessToken: answer.access_token,
        expiresAtLocal: Date.now() + answer.expires_in * 1000,
        userId: answer.user.id,
      };
      const same =
        state.status === "signed_in" && state.session.id === answer.session.id;
      setState(
        { status: "signed_in", user: answer.user, session: answer.session },
        {
          type: same ? "refreshed" : "signed_in",
          user: answer.user,
          session: answer.session,
        },
      );
    })().finally(() => {
      // A sign out drops a request, and another one may have taken its place.
      if (inFlight === call) {
        inFlight = null;
      }
    });
    inFlight = call;
    return call;
  };

  const getHeld = async (): Promise<Held | null> => {
    if (held !== null && held.expiresAtLocal - Date.now() >= marginMs) {
      return held;
    }
    try {
      await fetchToken();
    } catch (error) {
      // A failed fetch keeps a token that has not run out yet.
      if (held !== null && held.expiresAtLocal > Date.now()) {
        return held;
      }
      throw error;
    }
    return held;
  };
  const getAccessToken = async (): Promise<string | null> =>
    (await getHeld())?.accessToken ?? null;

  // The ID of the user each call was first sent as, `null` for a guest. Nobody else sends it again.
  const users = new WeakMap<ApiCall, string | null>();

  const revalidate = (afterInFlight = false) => {
    const ask = () => fetchToken().catch(() => undefined);
    if (afterInFlight && inFlight !== null) {
      void inFlight.catch(() => undefined).then(ask);
      return;
    }
    void ask();
  };

  const credential: Credential = {
    async headers(call: ApiCall) {
      if (!isBrowserPage()) {
        throw new OrvanoError(browserOnly, { code: "sdk.browser_only" });
      }
      if (
        refused.has(call.operation) ||
        (!call.authenticated && call.secretResponse)
      ) {
        throw new OrvanoError(serverOnly, { code: "sdk.server_only" });
      }
      if (!call.authenticated) {
        return {};
      }
      const current = await getHeld();
      const user = current?.userId ?? null;
      const first = users.get(call);
      if (first !== undefined && first !== user) {
        throw userChanged(call.operation);
      }
      users.set(call, user);
      return current === null
        ? {}
        : { Authorization: `Bearer ${current.accessToken}` };
    },

    recover(error: OrvanoApiError) {
      if (
        error.code === "auth.token_expired" ||
        error.code === "auth.token_invalid"
      ) {
        // The route refreshes on the next fetch; the transport sends the call once more with the same key.
        held = null;
        return Promise.resolve(true);
      }
      if (error.code === "auth.session_ended") {
        held = null;
        revalidate();
      }
      return Promise.resolve(false);
    },

    observe(_call: ApiCall, body: unknown) {
      if (isTokenBody(body)) {
        const answer = body as {
          access_token: string | null;
          refresh_token: string | null;
        };
        answer.access_token = null;
        answer.refresh_token = null;
      }
    },
  };

  const services = createClientServices(
    createTransport({
      url: config.url,
      project: config.project,
      fetch: fetchFn,
      credentials: "omit",
      credential,
    }),
  );

  const session: BrowserSession = {
    get: () =>
      state.status === "signed_in"
        ? { user: state.user, session: state.session }
        : null,
    getAccessToken,
    onChange(listener) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    async refresh() {
      await fetchToken();
      return state;
    },
    async signOut(options) {
      generation++;
      inFlight = null;
      let failure: { readonly error: unknown } | undefined;
      try {
        await route(
          "sign-out",
          options?.everywhere === true
            ? JSON.stringify({ everywhere: true })
            : undefined,
        );
      } catch (error) {
        failure = { error };
      }
      // A token request that started meanwhile may have left before the cookies were gone.
      generation++;
      inFlight = null;
      answeredAt = Date.now();
      signOutLocally();
      if (failure !== undefined) {
        throw failure.error;
      }
    },
  };

  // Read through a function: TypeScript keeps no narrowing of `held` across the await above.
  const heldToken = (): string | null => held?.accessToken ?? null;
  // The realtime credential is the token route's answer; a renew asks the route again, which refreshes the session
  // when the token it holds was refused (spec 0048, AC-6).
  const realtimeAuth: RealtimeAuth = {
    token: getAccessToken,
    async renew(current) {
      if (
        held !== null &&
        held.accessToken !== current &&
        held.expiresAtLocal - Date.now() >= marginMs
      ) {
        return held.accessToken;
      }
      held = null;
      await fetchToken();
      return heldToken();
    },
    onChange(listener) {
      return session.onChange((event) => {
        listener(
          event.type === "signed_out"
            ? { kind: "signed_out", userId: null }
            : { kind: event.type, userId: event.user.id },
        );
      });
    },
  };
  const realtime = browserOnlyRealtime(
    createRealtime({
      base: checkUrl(config.url),
      project: config.project,
      auth: realtimeAuth,
    }),
  );

  return {
    client: { ...services, db: createDb(services.row), session, realtime },
    subscribe: (onStoreChange) => {
      subscribers.add(onStoreChange);
      return () => {
        subscribers.delete(onStoreChange);
      };
    },
    getSnapshot: () => state,
    lastAnswerAt: () => answeredAt,
    revalidate,
  };
}

/** The realtime client, refusing to open anything while the page renders on the server (spec 0048, AC-17). */
function browserOnlyRealtime(realtime: OrvanoRealtime): OrvanoRealtime {
  const on = realtime.on.bind(realtime) as (
    type: string,
    fn: (value: never) => void,
  ) => () => void;
  const check = (): void => {
    if (!isBrowserPage()) {
      throw new OrvanoError(browserOnly, { code: "sdk.browser_only" });
    }
  };
  return {
    get status() {
      return realtime.status;
    },
    get error() {
      return realtime.error;
    },
    channel(name, options) {
      check();
      return realtime.channel(name, options);
    },
    presence(room) {
      check();
      return realtime.presence(room);
    },
    broadcast(room) {
      check();
      return realtime.broadcast(room);
    },
    on,
    connect() {
      check();
      realtime.connect();
    },
    disconnect() {
      realtime.disconnect();
    },
    close() {
      realtime.close();
    },
  };
}

/** The state while the page renders on the server. */
export function serverSnapshot(): BrowserSessionState {
  return loading;
}

async function routeError(
  response: Response,
  operation: string,
): Promise<OrvanoApiError> {
  let body: unknown;
  try {
    body = await response.json();
  } catch {
    body = undefined;
  }
  const problem =
    typeof body === "object" && body !== null
      ? (body as Record<string, unknown>)
      : {};
  const text = (value: unknown, fallback: string) =>
    typeof value === "string" ? value : fallback;
  return new OrvanoApiError({
    status: response.status,
    code: text(problem.code, "sdk.unexpected_response"),
    title: text(problem.title, "Unexpected response"),
    detail: text(
      problem.detail,
      `The app's Orvano route answered ${response.status}.`,
    ),
    hint: text(
      problem.hint,
      "Check that the app exports createRouteHandlers() at apiPath.",
    ),
    docsUrl: null,
    requestId: null,
    errors: [],
    retryAfter: parseRetryAfter(response.headers.get("Retry-After")),
    operation,
  });
}
