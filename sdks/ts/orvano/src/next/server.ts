// The `orvano/next` entry: the server client, the route handlers and the provider (spec 0023, AC-1).

import { cookies, headers } from "next/headers.js";

import type { NextOptions } from "./config.ts";
import type { AnyDatabase, GenericDatabase } from "../core/db/database.ts";
import { createServerClientWith, type ServerClient } from "./server-client.ts";

export type { NextOptions } from "./config.ts";
export type {
  EmailLinkInput,
  SearchParamsLike,
  ServerClient,
  ServerSession,
  ServerSessionState,
} from "./server-client.ts";
export type { EmailLinkResult } from "../core/email-link.ts";
export { createRouteHandlers } from "./route-handlers.ts";
export type { RouteHandlers, TokenAnswer } from "./route-handlers.ts";
export { OrvanoProvider } from "./provider.ts";
export type { OrvanoProviderProps } from "./provider.ts";
export {
  OrvanoApiError,
  OrvanoError,
  OrvanoNetworkError,
} from "../core/errors.ts";

/**
 * A user client for the request being served, on its session cookies. Use it in Server Components (reads only),
 * Server Actions and Route Handlers (sign in and sign out too). It never refreshes; `orvanoProxy` does that before the
 * request renders. Do not call it inside `"use cache"`: it reads the request's cookies.
 */
export function createServerClient<D extends GenericDatabase = AnyDatabase>(
  options?: NextOptions,
): Promise<ServerClient<D>> {
  return Promise.resolve(
    createServerClientWith<D>(
      {
        cookies: () => cookies(),
        userAgent: async () => (await headers()).get("user-agent"),
        headers: () => headers(),
      },
      options,
    ),
  );
}
