// `createServerClient`: a user client for one request of a Next.js server, on the session cookies (spec 0023, AC-3
// to AC-6). It never refreshes; the proxy and the token route do.

import { cache } from "react";

import {
  createClientServices,
  type ClientServices,
} from "../generated/client/index.ts";
import type { User, UserSession } from "../generated/client/models.ts";
import { createTransport, type Credential } from "../core/create-transport.ts";
import type { EmailLinkResult } from "../core/email-link.ts";
import { OrvanoApiError, OrvanoError } from "../core/errors.ts";
import { isTokenBody, sessionOperations } from "../core/session.ts";
import type { AnyDatabase, GenericDatabase } from "../core/db/database.ts";
import { createDb, type DbClient } from "../core/db/db.ts";
import type { ApiCall } from "../core/transport.ts";
import { serverConfig, type NextConfig, type NextOptions } from "./config.ts";
import { forwardingHeaders, type HeaderSource } from "./forwarding.ts";
import {
  accessCookie,
  deletePair,
  writePair,
  type CookieReader,
  type CookieWriter,
} from "./cookies.ts";

/** The cookies and headers of the request being served. Next's own, or a test's. */
export type RequestScope = {
  cookies(): Promise<CookieReader & CookieWriter>;
  userAgent(): Promise<string | null>;
  /** The request headers, for the end user's address when a forwarding key is set (spec 0026). */
  headers?(): Promise<HeaderSource>;
};

/** A Next `searchParams` object. */
export type SearchParamsLike = Readonly<
  Record<string, string | readonly string[] | undefined>
>;

/** What `handleEmailLink` reads a link from. */
export type EmailLinkInput =
  URL | string | URLSearchParams | FormData | SearchParamsLike;

/** The signed in user and their session. */
export type ServerSessionState = {
  readonly user: User;
  readonly session: UserSession;
};

/** The session helpers of a server client. */
export type ServerSession = {
  /** The user and session from Orvano, or `null` when signed out. One request per render for the same token. */
  get(): Promise<ServerSessionState | null>;
  /** The access token cookie's value, or `null`. */
  getAccessToken(): Promise<string | null>;
  /**
   * Ends the session at Orvano and always deletes both cookies. With `everywhere`, it throws when Orvano did not
   * confirm, so you know other devices may still be signed in.
   */
  signOut(options?: { readonly everywhere?: boolean }): Promise<void>;
};

/** A user client for the request being served. */
export type ServerClient<D extends GenericDatabase = AnyDatabase> =
  ClientServices & {
    /** Chained, typed queries on the project's tables as the signed in user (spec 0036). */
    readonly db: DbClient<D>;
    readonly session: ServerSession;
    /**
     * Handles an Orvano email link from a URL, query, form or `searchParams`: signs in with a magic link (writing the
     * cookies), verifies an email, or answers a reset token. Answers `null` when there is no token.
     */
    handleEmailLink(input: EmailLinkInput): Promise<EmailLinkResult | null>;
  };

const userAgentLimit = 512;

const readOnlyMessage =
  "Next.js refused to write the session cookies here: sign in and sign out run in a Server Action or a Route Handler, never while a Server Component renders.";

/** One `auth.getSession` per render for the same instance, project and token (React `cache`, Server Components only). */
const readSession = cache(
  async (
    url: string,
    project: string,
    token: string,
    fetchFn: typeof globalThis.fetch,
    retries: number,
    timeout: number,
    forwardingKey: string,
    clientIp: string,
  ): Promise<ServerSessionState> => {
    const { auth } = createClientServices(
      createTransport({
        url,
        project,
        fetch: fetchFn,
        retries,
        timeout,
        credential: {
          headers: (call) => {
            const headers: Record<string, string> =
              forwardingKey === ""
                ? {}
                : {
                    "Orvano-Forwarding-Key": forwardingKey,
                    "Orvano-Client-Ip": clientIp,
                  };
            if (call.authenticated) {
              headers.Authorization = `Bearer ${token}`;
            }
            return headers;
          },
        },
      }),
    );
    const current = await auth.getSession();
    return { user: current.user, session: current.session };
  },
);

/** Builds a server client on a request scope; `createServerClient` passes Next's. */
export function createServerClientWith<D extends GenericDatabase = AnyDatabase>(
  scope: RequestScope,
  options?: NextOptions,
): ServerClient<D> {
  const config = serverConfig(options);

  const write = async (change: (writer: CookieWriter) => void) => {
    const jar = await scope.cookies();
    try {
      change(jar);
    } catch (error) {
      throw new OrvanoError(readOnlyMessage, {
        code: "sdk.cookies_read_only",
        cause: error,
      });
    }
  };

  const forwarded = async () =>
    config.forwarding.key === null || scope.headers === undefined
      ? {}
      : forwardingHeaders(config.forwarding, await scope.headers());

  const credential: Credential = {
    async headers(call: ApiCall) {
      const headers: Record<string, string> = await forwarded();
      const userAgent = await scope.userAgent();
      if (userAgent !== null && userAgent !== "") {
        headers["User-Agent"] = userAgent.slice(0, userAgentLimit);
      }
      if (call.authenticated) {
        const token = (await scope.cookies()).get(accessCookie)?.value;
        if (token !== undefined && token !== "") {
          headers.Authorization = `Bearer ${token}`;
        }
      }
      return headers;
    },

    async recover(error: OrvanoApiError) {
      if (error.code === "auth.session_ended") {
        await write(deletePair).catch(() => undefined);
      }
      return false;
    },

    async observe(call: ApiCall, body: unknown) {
      if (isTokenBody(body)) {
        const tokens = { ...body };
        // The tokens live in the cookies only: a Server Action that returns this answer sends no token to the browser.
        const answer = body as {
          access_token: string | null;
          refresh_token: string | null;
        };
        answer.access_token = null;
        answer.refresh_token = null;
        await write((jar) => {
          writePair(jar, tokens);
        });
        return;
      }
      if (
        call.operation === sessionOperations.endSession ||
        call.operation === sessionOperations.endSessions
      ) {
        await write(deletePair);
      }
    },
  };

  const services = createClientServices(
    createTransport({
      url: config.url,
      project: config.project,
      fetch: config.fetch,
      retries: config.retries,
      timeout: config.timeout,
      credential,
    }),
  );

  return {
    ...services,
    db: createDb<D>(services.row),
    session: serverSession(scope, config, services, write, forwarded),
    handleEmailLink: (input) => handleEmailLink(services, input),
  };
}

function serverSession(
  scope: RequestScope,
  config: NextConfig,
  services: ClientServices,
  write: (change: (writer: CookieWriter) => void) => Promise<void>,
  forwarded: () => Promise<Record<string, string>>,
): ServerSession {
  const accessToken = async () =>
    (await scope.cookies()).get(accessCookie)?.value || null;

  return {
    getAccessToken: accessToken,

    async get() {
      const token = await accessToken();
      if (token === null) {
        return null;
      }
      try {
        // Plain strings, so React's cache still matches one read per render.
        const headers = await forwarded();
        return await readSession(
          config.url,
          config.project,
          token,
          config.fetch,
          config.retries,
          config.timeout,
          headers["Orvano-Forwarding-Key"] ?? "",
          headers["Orvano-Client-Ip"] ?? "",
        );
      } catch (error) {
        if (error instanceof OrvanoApiError && error.status === 401) {
          if (error.code === "auth.session_ended") {
            await write(deletePair).catch(() => undefined);
          }
          return null;
        }
        throw error;
      }
    },

    async signOut(options) {
      const everywhere = options?.everywhere === true;
      const token = await accessToken();
      let failure: { readonly error: unknown } | undefined;
      if (token === null) {
        failure = {
          error: new OrvanoError(
            "There was no access token to end the other sessions with; they may still be signed in.",
            { code: "sdk.session_unavailable" },
          ),
        };
      } else {
        try {
          if (everywhere) {
            await services.auth.endSessions();
          } else {
            await services.auth.endSession();
          }
        } catch (error) {
          if (
            error instanceof OrvanoError &&
            error.code === "sdk.cookies_read_only"
          ) {
            throw error;
          }
          failure = { error };
        }
      }
      await write(deletePair);
      if (everywhere && failure !== undefined) {
        throw failure.error;
      }
    },
  };
}

/** Reads one parameter from any input `handleEmailLink` takes. */
function linkParams(input: EmailLinkInput): (name: string) => string | null {
  if (input instanceof URL) {
    return (name) => input.searchParams.get(name);
  }
  if (typeof input === "string") {
    const params = new URL(input, "http://localhost").searchParams;
    return (name) => params.get(name);
  }
  if (input instanceof URLSearchParams) {
    return (name) => input.get(name);
  }
  if (typeof FormData !== "undefined" && input instanceof FormData) {
    return (name) => {
      const value = input.get(name);
      return typeof value === "string" ? value : null;
    };
  }
  const record = input as SearchParamsLike;
  return (name) => {
    const value = record[name];
    if (typeof value === "string") {
      return value;
    }
    return Array.isArray(value) && typeof value[0] === "string"
      ? value[0]
      : null;
  };
}

async function handleEmailLink(
  services: ClientServices,
  input: EmailLinkInput,
): Promise<EmailLinkResult | null> {
  const read = linkParams(input);
  const token = read("orvano_token");
  const action = read("orvano_action");
  if (token === null || token === "") {
    return null;
  }
  if (action === "magic_link") {
    const tokens = await services.auth.signInWithMagicLink({ token });
    return { action, user: tokens.user };
  }
  if (action === "verify_email") {
    const user = await services.auth.verifyEmail({ token });
    return { action, user };
  }
  return { action, token };
}
