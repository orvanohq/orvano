import { createManagementServices } from "@orvano/management";
import {
  createTransport,
  type ApiCall,
  type Transport,
  type WriteOptions,
} from "orvano";

import { currentCsrfToken, noticeFailure } from "./client";

/** The methods that change something, and so carry `Orvano-Csrf` (spec 0010). */
const changes = new Set<ApiCall["method"]>(["POST", "PATCH", "DELETE"]);

/**
 * The SDK transport on the page's own origin with the session cookie (spec 0019, AC-18). It never retries by itself
 * (spec 0010), and it sends `Orvano-Csrf` on every change, anonymous ones included, once a session read gave a token.
 */
const base = createTransport({
  url: "/",
  credentials: "same-origin",
  retries: 0,
  credential: {
    headers(call) {
      const token = currentCsrfToken();
      return changes.has(call.method) && token ? { "Orvano-Csrf": token } : {};
    },
  },
});

/**
 * The console's `Transport`: the SDK transport, plus the signed out and access changed handlers on every failed
 * call before its error is rethrown.
 */
const transport: Transport = {
  async request<T>(call: ApiCall, options?: WriteOptions): Promise<T> {
    try {
      return await base.request<T>(call, options);
    } catch (error) {
      noticeFailure(error);
      throw error;
    }
  },
};

/** The management services on the console transport. Every console call goes through them. */
export const management = createManagementServices(transport);
