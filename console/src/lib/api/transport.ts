import { createManagementServices } from "@orvano/management";
import type { ApiCall, Transport, WriteOptions } from "orvano";

import { apiFetch } from "./client";

/** The methods `apiFetch` knows. */
const methods = new Set(["GET", "POST", "PATCH", "DELETE"] as const);
type Method = typeof methods extends Set<infer M> ? M : never;

function isMethod(method: string): method is Method {
  return (methods as Set<string>).has(method);
}

/**
 * The console's `Transport` for the generated services (spec 0015, "Console"): each call goes through `apiFetch`, so
 * the session cookie, the CSRF header, problem answers and the signed out and access changed handlers stay as they
 * are. The SDK core of feature 21 replaces it.
 */
export const consoleTransport: Transport = {
  request<T>(call: ApiCall, options?: WriteOptions): Promise<T> {
    if (!call.path.startsWith("/v1/")) {
      throw new Error(`The console calls /v1/ paths only, not ${call.path}.`);
    }
    if (!isMethod(call.method)) {
      throw new Error(`apiFetch does not send ${call.method}.`);
    }

    const query = new URLSearchParams();
    for (const [name, value] of Object.entries(call.query ?? {})) {
      if (value !== null && value !== undefined) {
        query.append(name, String(value));
      }
    }
    const text = query.toString();
    const search = text ? `?${text}` : "";

    const headers: Record<string, string> = { ...call.headers };
    if (call.dryRun) {
      headers["Orvano-Dry-Run"] = "true";
    }
    if (options?.idempotencyKey !== undefined) {
      headers["Idempotency-Key"] = options.idempotencyKey;
    }

    return apiFetch<T>(call.path.slice("/v1".length) + search, {
      method: call.method,
      body: call.body,
      signal: options?.signal,
      headers,
      project: call.project,
    });
  },
};

/** The management services on the console transport. */
export const management = createManagementServices(consoleTransport);
