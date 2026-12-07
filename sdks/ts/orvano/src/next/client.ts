"use client";

// The `orvano/next/client` entry (spec 0023, AC-1): hooks for client components. Named re-exports only.

export { useOrvano, useSession } from "./client/hooks.ts";
export type {
  BrowserClient,
  BrowserSession,
  BrowserSessionEvent,
  BrowserSessionState,
} from "./client/browser-client.ts";
export {
  OrvanoApiError,
  OrvanoError,
  OrvanoNetworkError,
  isOrvanoError,
} from "../core/errors.ts";
