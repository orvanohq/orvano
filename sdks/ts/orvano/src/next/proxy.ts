// The `orvano/next/proxy` entry: `orvanoProxy` refreshes the session cookies before a request renders (spec 0023,
// AC-7, AC-8). It imports nothing from React or a client module.

import { NextResponse, type NextRequest } from "next/server.js";

import {
  lazy,
  serverConfig,
  type NextConfig,
  type NextOptions,
} from "./config.ts";
import {
  cookieHeaderWith,
  deletePair,
  readPair,
  writePair,
} from "./cookies.ts";
import { isFresh } from "./jwt.ts";
import { forwardingHeaders } from "./forwarding.ts";
import { proxyBudgetMs, refreshTokens } from "./refresh.ts";

export type { NextOptions } from "./config.ts";

/** The options of `orvanoProxy`. */
export type ProxyOptions = NextOptions & {
  /**
   * Builds the response from the forwarded request headers, for an app's own redirects, rewrites or locale handling.
   * The proxy then adds the session cookies and `Cache-Control`. Default: `NextResponse.next` with those headers.
   */
  respond?: (requestHeaders: Headers) => NextResponse | Promise<NextResponse>;
};

const configs = new WeakMap<object, () => NextConfig>();
const defaultConfig = lazy(() => serverConfig());

function configOf(options: ProxyOptions | undefined): NextConfig {
  if (options === undefined) {
    return defaultConfig();
  }
  let config = configs.get(options);
  if (config === undefined) {
    config = lazy(() => serverConfig(options));
    configs.set(options, config);
  }
  return config();
}

function isPrefetch(headers: Headers): boolean {
  if (headers.get("next-router-prefetch") === "1") {
    return true;
  }
  const purpose = `${headers.get("sec-purpose") ?? ""} ${headers.get("purpose") ?? ""}`;
  return purpose.toLowerCase().includes("prefetch");
}

function isUnder(path: string, apiPath: string): boolean {
  return path === apiPath || path.startsWith(`${apiPath}/`);
}

async function build(
  options: ProxyOptions | undefined,
  requestHeaders: Headers,
): Promise<NextResponse> {
  return options?.respond !== undefined
    ? options.respond(requestHeaders)
    : NextResponse.next({ request: { headers: requestHeaders } });
}

/**
 * Refreshes the session cookies when the access token is missing or near its end, so Server Components, Server
 * Actions and Route Handlers of this request read fresh tokens. Call it from the app's `proxy.ts`. Never throws for a
 * failed refresh: the request then goes on as it came.
 */
export async function orvanoProxy(
  request: NextRequest,
  options?: ProxyOptions,
): Promise<NextResponse> {
  const pass = () => build(options, new Headers(request.headers));

  const config = configOf(options);
  const path = `${request.nextUrl.basePath}${request.nextUrl.pathname}`;
  if (isUnder(path, config.apiPath) || isPrefetch(request.headers)) {
    return pass();
  }

  const { access, refresh } = readPair(request.cookies);
  if (refresh === undefined || isFresh(access)) {
    return pass();
  }

  const outcome = await refreshTokens({
    url: config.url,
    project: config.project,
    fetch: config.fetch,
    refreshToken: refresh,
    userAgent: request.headers.get("user-agent"),
    forwarded: forwardingHeaders(config.forwarding, request.headers),
    budgetMs: proxyBudgetMs,
  });

  if (outcome.kind === "failed") {
    return pass();
  }

  const requestHeaders = new Headers(request.headers);
  const cookie = cookieHeaderWith(
    request.headers.get("cookie"),
    outcome.kind === "refreshed"
      ? {
          access: outcome.tokens.access_token,
          refresh: outcome.tokens.refresh_token,
        }
      : null,
  );
  if (cookie === "") {
    requestHeaders.delete("cookie");
  } else {
    requestHeaders.set("cookie", cookie);
  }

  const response = await build(options, requestHeaders);
  if (outcome.kind === "refreshed") {
    writePair(response.cookies, outcome.tokens);
  } else {
    deletePair(response.cookies);
  }
  response.headers.set("Cache-Control", "private, no-store");
  return response;
}
