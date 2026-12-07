// `createRouteHandlers`: the app's `token` and `sign-out` routes for client components (spec 0023, AC-9 to AC-11).

import { NextResponse, type NextRequest } from "next/server.js";

import { createClientServices } from "../generated/client/index.ts";
import type { User, UserSession } from "../generated/client/models.ts";
import { createTransport } from "../core/create-transport.ts";
import { OrvanoApiError } from "../core/errors.ts";
import {
  lazy,
  serverConfig,
  type NextConfig,
  type NextOptions,
} from "./config.ts";
import { deletePair, readPair, writePair } from "./cookies.ts";
import { forwardingHeaders } from "./forwarding.ts";
import { isFresh, secondsLeft } from "./jwt.ts";
import { isSameOrigin, problem } from "./errors.ts";
import {
  refreshTokens,
  routeBudgetMs,
  type RefreshOutcome,
} from "./refresh.ts";

/** The route handlers to export from `app/api/orvano/[action]/route.ts`. */
export type RouteHandlers = {
  GET(request: NextRequest): Promise<Response>;
  POST(request: NextRequest): Promise<Response>;
};

/** What `POST <apiPath>/token` answers. */
export type TokenAnswer =
  | {
      readonly access_token: string;
      readonly expires_in: number;
      readonly user: User;
      readonly session: UserSession;
    }
  | {
      readonly access_token: null;
      readonly expires_in: null;
      readonly user: null;
      readonly session: null;
    };

const readTimeoutMs = 8_000;
const bodyLimit = 1024;
const actions = new Set(["token", "sign-out"]);

const signedOut: TokenAnswer = {
  access_token: null,
  expires_in: null,
  user: null,
  session: null,
};

/** Builds the two route handlers. The options are checked on the first request, so a build needs no environment. */
export function createRouteHandlers(options?: NextOptions): RouteHandlers {
  const config = lazy(() => serverConfig(options));

  return {
    GET(request) {
      const action = actionOf(request);
      return Promise.resolve(
        actions.has(action)
          ? problem(
              405,
              "request.method_not_allowed",
              "Method not allowed",
              `${action} takes POST only.`,
              "Send a POST from a page of this site.",
              { Allow: "POST" },
            )
          : notFound(action),
      );
    },

    async POST(request) {
      const action = actionOf(request);
      if (!actions.has(action)) {
        return notFound(action);
      }
      if (!isSameOrigin(request.headers)) {
        return problem(
          403,
          "sdk.cross_site_request",
          "Cross site request",
          "This route answers pages of this same site only.",
          "Call it with fetch from a page of this site.",
        );
      }
      return action === "token"
        ? token(request, config())
        : signOut(request, config());
    },
  };
}

function actionOf(request: NextRequest): string {
  const parts = request.nextUrl.pathname.split("/").filter((p) => p !== "");
  return decodeURIComponent(parts.at(-1) ?? "");
}

function notFound(action: string): Response {
  return problem(
    404,
    "request.not_found",
    "Not found",
    `There is no Orvano route named "${action}".`,
    "The routes are token and sign-out.",
  );
}

function unavailable(detail: string): Response {
  return problem(
    503,
    "sdk.session_unavailable",
    "Session unavailable",
    detail,
    "Try again in a moment.",
  );
}

function userAgent(request: NextRequest): string | null {
  return request.headers.get("user-agent");
}

function refresh(
  request: NextRequest,
  config: NextConfig,
  refreshToken: string,
): Promise<RefreshOutcome> {
  return refreshTokens({
    url: config.url,
    project: config.project,
    fetch: config.fetch,
    refreshToken,
    userAgent: userAgent(request),
    forwarded: forwardingHeaders(config.forwarding, request.headers),
    budgetMs: routeBudgetMs,
  });
}

function answer(body: TokenAnswer): NextResponse {
  return NextResponse.json(body, { headers: { "Cache-Control": "no-store" } });
}

async function token(
  request: NextRequest,
  config: NextConfig,
): Promise<Response> {
  let { access, refresh: refreshToken } = readPair(request.cookies);
  const hadCookies = access !== undefined || refreshToken !== undefined;
  let fresh: Parameters<typeof writePair>[1] | undefined;

  const end = () => {
    const response = answer(signedOut);
    if (hadCookies) {
      deletePair(response.cookies);
    }
    return response;
  };
  const respond = (body: TokenAnswer) => {
    const response = answer(body);
    if (fresh !== undefined) {
      writePair(response.cookies, fresh);
    }
    return response;
  };

  // Refresh when the access token is missing or near its end; at most twice (again after a 401 on the read).
  const renew = async (): Promise<"ok" | "ended" | "failed"> => {
    if (refreshToken === undefined) {
      return "ended";
    }
    const outcome = await refresh(request, config, refreshToken);
    if (outcome.kind === "refreshed") {
      fresh = outcome.tokens;
      access = outcome.tokens.access_token;
      refreshToken = outcome.tokens.refresh_token;
      return "ok";
    }
    return outcome.kind;
  };

  if (!hadCookies) {
    return end();
  }
  if (!isFresh(access)) {
    const renewed = await renew();
    if (renewed === "ended") {
      return end();
    }
    if (renewed === "failed") {
      return unavailable("Orvano could not refresh the session.");
    }
  }

  for (let read = 1; ; read++) {
    if (access === undefined) {
      return end();
    }
    try {
      const { auth } = createClientServices(
        createTransport({
          url: config.url,
          project: config.project,
          fetch: config.fetch,
          retries: 1,
          timeout: readTimeoutMs,
          credential: {
            headers: (call) => {
              const headers: Record<string, string> = forwardingHeaders(
                config.forwarding,
                request.headers,
              );
              const agent = userAgent(request);
              if (agent !== null) {
                headers["User-Agent"] = agent.slice(0, 512);
              }
              if (call.authenticated && access !== undefined) {
                headers.Authorization = `Bearer ${access}`;
              }
              return headers;
            },
          },
        }),
      );
      const current = await auth.getSession();
      return respond({
        access_token: access,
        expires_in: secondsLeft(access),
        user: current.user,
        session: current.session,
      });
    } catch (error) {
      if (!(error instanceof OrvanoApiError) || error.status !== 401) {
        return unavailable("Orvano could not read the session.");
      }
      if (
        read === 1 &&
        (error.code === "auth.token_expired" ||
          error.code === "auth.token_invalid")
      ) {
        // A revoked signing key or a clock gap: the refresh token may still be good.
        const renewed = await renew();
        if (renewed === "ok") {
          continue;
        }
        if (renewed === "failed") {
          return unavailable("Orvano could not refresh the session.");
        }
        return end();
      }
      if (error.code === "auth.session_ended" || refreshToken === undefined) {
        return end();
      }
      return unavailable("Orvano refused the session token.");
    }
  }
}

async function readBody(
  request: NextRequest,
): Promise<{ everywhere: boolean } | null> {
  const text = await request.text();
  if (new TextEncoder().encode(text).length > bodyLimit) {
    return null;
  }
  if (text.trim() === "") {
    return { everywhere: false };
  }
  let value: unknown;
  try {
    value = JSON.parse(text);
  } catch {
    return null;
  }
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return null;
  }
  const entries = Object.entries(value as Record<string, unknown>);
  if (
    entries.some(([name, v]) => name !== "everywhere" || typeof v !== "boolean")
  ) {
    return null;
  }
  return {
    everywhere: (value as { everywhere?: boolean }).everywhere === true,
  };
}

async function signOut(
  request: NextRequest,
  config: NextConfig,
): Promise<Response> {
  const body = await readBody(request);
  if (body === null) {
    return problem(
      400,
      "request.validation_failed",
      "Validation failed",
      'The body must be empty or a JSON object such as {"everywhere":true}, at most 1024 bytes.',
      "Send no body to sign out here, or everywhere: true to sign out on every device.",
    );
  }

  const pair = readPair(request.cookies);
  let access = pair.access;
  const refreshToken = pair.refresh;
  const done = (status: 204 | 503) => {
    const response =
      status === 204
        ? new NextResponse(null, {
            status: 204,
            headers: { "Cache-Control": "no-store" },
          })
        : NextResponse.json(
            {
              type: "about:blank",
              title: "Session unavailable",
              status: 503,
              detail:
                "Orvano did not confirm that every session ended; other devices may still be signed in.",
              code: "sdk.session_unavailable",
              hint: "Try signing out everywhere again in a moment.",
            },
            {
              status: 503,
              headers: {
                "Content-Type": "application/problem+json",
                "Cache-Control": "no-store",
              },
            },
          );
    deletePair(response.cookies);
    return response;
  };

  if (access === undefined && refreshToken === undefined) {
    return new NextResponse(null, {
      status: 204,
      headers: { "Cache-Control": "no-store" },
    });
  }

  if (refreshToken !== undefined && !isFresh(access)) {
    const outcome = await refresh(request, config, refreshToken);
    if (outcome.kind === "refreshed") {
      access = outcome.tokens.access_token;
    } else if (outcome.kind === "ended") {
      access = undefined;
    }
  }

  let confirmed = false;
  if (access !== undefined) {
    const bearer = access;
    const { auth } = createClientServices(
      createTransport({
        url: config.url,
        project: config.project,
        fetch: config.fetch,
        retries: 1,
        timeout: readTimeoutMs,
        credential: {
          headers: (call) => {
            const headers: Record<string, string> = forwardingHeaders(
              config.forwarding,
              request.headers,
            );
            const agent = userAgent(request);
            if (agent !== null) {
              headers["User-Agent"] = agent.slice(0, 512);
            }
            if (call.authenticated) {
              headers.Authorization = `Bearer ${bearer}`;
            }
            return headers;
          },
        },
      }),
    );
    try {
      if (body.everywhere) {
        await auth.endSessions();
      } else {
        await auth.endSession();
      }
      confirmed = true;
    } catch {
      confirmed = false;
    }
  }

  return done(body.everywhere && !confirmed ? 503 : 204);
}
