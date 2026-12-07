// The options every `orvano/next` helper takes, and their defaults from the environment (spec 0023, AC-1).

import {
  checkFetch,
  checkProject,
  checkRetries,
  checkTimeout,
  checkUrl,
} from "../core/options.ts";
import {
  checkClientIp,
  checkForwardingKey,
  checkTrustedProxyHops,
  type ClientIpOption,
  type Forwarding,
} from "./forwarding.ts";

/** The options of `createServerClient`, `createRouteHandlers` and `orvanoProxy`. */
export type NextOptions = {
  /** The Orvano instance. Default `ORVANO_URL` (server only), else `NEXT_PUBLIC_ORVANO_URL`. */
  readonly url?: string | URL;
  /** The project, such as `"prj_01hzy..."`. Default `NEXT_PUBLIC_ORVANO_PROJECT`. */
  readonly project?: string;
  /** The path the browser fetches the route handlers at. Default `/api/orvano`; include a Next `basePath`. */
  readonly apiPath?: string;
  readonly fetch?: typeof globalThis.fetch;
  /** Retries after the first attempt of a safe server client call, 0 to 10. Default 2. */
  readonly retries?: number;
  /** Milliseconds a server client attempt may take, 0 to 600000, where 0 means none. Default 30000. */
  readonly timeout?: number;
  /**
   * A key holding only `auth.forward_client_ip`, so Orvano sees each end user's address instead of this server's
   * (spec 0026). Default `ORVANO_FORWARDING_KEY`. Server only: never give it a `NEXT_PUBLIC_` name.
   */
  readonly forwardingKey?: string;
  /** Reads the end user's address from the request headers, for a proxy the default rule does not fit. */
  readonly clientIp?: ClientIpOption;
  /**
   * How many appending proxies sit in front of the app, 1 to 10: the address is that many `X-Forwarded-For` values
   * from the right. Default 1 (Vercel, Netlify, or one Caddy or nginx). Raise it behind a CDN plus a proxy.
   */
  readonly trustedProxyHops?: number;
};

/** Options checked and filled in. */
export type NextConfig = {
  readonly url: string;
  readonly project: string;
  readonly apiPath: string;
  readonly fetch: typeof globalThis.fetch;
  readonly retries: number;
  readonly timeout: number;
  readonly forwarding: Forwarding;
};

/** Where the browser fetches the route handlers when no `apiPath` is given. */
export const defaultApiPath = "/api/orvano";

type Environment = {
  readonly orvanoUrl: string | undefined;
  readonly publicUrl: string | undefined;
  readonly project: string | undefined;
  readonly forwardingKey: string | undefined;
};

/**
 * The four variables the helpers read. Each is named in full, so Next can inline the `NEXT_PUBLIC_` ones where it
 * bundles this file; an empty value counts as unset.
 */
export function environment(): Environment {
  if (typeof process === "undefined") {
    return {
      orvanoUrl: undefined,
      publicUrl: undefined,
      project: undefined,
      forwardingKey: undefined,
    };
  }
  return {
    orvanoUrl: process.env.ORVANO_URL || undefined,
    publicUrl: process.env.NEXT_PUBLIC_ORVANO_URL || undefined,
    project: process.env.NEXT_PUBLIC_ORVANO_PROJECT || undefined,
    forwardingKey: process.env.ORVANO_FORWARDING_KEY || undefined,
  };
}

/** Checks the Orvano URL; `"/"` is refused, since a server has no page origin. */
export function checkNextUrl(url: unknown, names: string): string {
  if (url === undefined || url === null || url === "") {
    throw new TypeError(
      `orvano/next needs the Orvano URL: pass url, or set ${names}.`,
    );
  }
  if (url === "/") {
    throw new TypeError(
      `orvano/next needs an absolute Orvano URL, not "/" (from url or ${names}).`,
    );
  }
  try {
    return checkUrl(url);
  } catch (error) {
    throw new TypeError(`${(error as Error).message} (from url or ${names}).`, {
      cause: error,
    });
  }
}

/** Checks the project ID. */
export function checkNextProject(project: unknown): string {
  if (project === undefined || project === null || project === "") {
    throw new TypeError(
      "orvano/next needs the project: pass project, or set NEXT_PUBLIC_ORVANO_PROJECT.",
    );
  }
  try {
    return checkProject(project);
  } catch (error) {
    throw new TypeError(
      `${(error as Error).message} (from project or NEXT_PUBLIC_ORVANO_PROJECT).`,
      { cause: error },
    );
  }
}

/** Checks `apiPath`: starts with `/`, does not end with `/`, and holds no `?`, `#` or `//`. */
export function checkApiPath(apiPath: unknown): string {
  if (apiPath === undefined) {
    return defaultApiPath;
  }
  if (
    typeof apiPath !== "string" ||
    !apiPath.startsWith("/") ||
    apiPath.endsWith("/") ||
    /[?#]|\/\//.test(apiPath)
  ) {
    throw new TypeError(
      'The apiPath option must be a path such as "/api/orvano": it starts with "/", does not end with "/", and holds no "?", "#" or "//".',
    );
  }
  return apiPath;
}

/**
 * The server's view: options first, then `ORVANO_URL`, `NEXT_PUBLIC_ORVANO_URL`, `NEXT_PUBLIC_ORVANO_PROJECT` and
 * `ORVANO_FORWARDING_KEY`.
 */
export function serverConfig(options: NextOptions = {}): NextConfig {
  const env = environment();
  return {
    url: checkNextUrl(
      options.url ?? env.orvanoUrl ?? env.publicUrl,
      "ORVANO_URL or NEXT_PUBLIC_ORVANO_URL",
    ),
    project: checkNextProject(options.project ?? env.project),
    apiPath: checkApiPath(options.apiPath),
    fetch: checkFetch(options.fetch),
    retries: checkRetries(options.retries),
    timeout: checkTimeout(options.timeout),
    forwarding: {
      key: checkForwardingKey(options.forwardingKey ?? env.forwardingKey),
      clientIp: checkClientIp(options.clientIp),
      trustedProxyHops: checkTrustedProxyHops(options.trustedProxyHops),
    },
  };
}

/** The browser's view, worked out on the server: never `ORVANO_URL`, which may be an address only the server reaches. */
export function browserConfig(options: {
  readonly url?: string | undefined;
  readonly project?: string | undefined;
  readonly apiPath?: string | undefined;
}): { url: string; project: string; apiPath: string } {
  const env = environment();
  return {
    url: checkNextUrl(options.url ?? env.publicUrl, "NEXT_PUBLIC_ORVANO_URL"),
    project: checkNextProject(options.project ?? env.project),
    apiPath: checkApiPath(options.apiPath),
  };
}

/** Runs `make` once, on first use, so a module scope call does not need the environment while Next builds. */
export function lazy<T>(make: () => T): () => T {
  let value: { readonly made: T } | undefined;
  return () => {
    value ??= { made: make() };
    return value.made;
  };
}
