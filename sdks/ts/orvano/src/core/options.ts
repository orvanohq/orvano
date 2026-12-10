// Checks for the options every client takes (spec 0019, AC-1). A bad option throws a TypeError that names it.
import type { WebSocketConstructor } from "./realtime/realtime.ts";

/** The default number of retries after the first attempt. */
export const defaultRetries = 2;

/** The default time an attempt may take, in milliseconds. */
export const defaultTimeout = 30_000;

/**
 * Checks `url` and answers the base every path is appended to: an absolute `http` or `https` URL with its trailing
 * `/` dropped (a path prefix is kept), or `""` for `"/"`, which leaves requests relative to the page's own origin.
 */
export function checkUrl(url: unknown): string {
  if (url === "/") {
    return "";
  }

  let parsed: URL;
  try {
    if (typeof url !== "string" && !(url instanceof URL)) {
      throw new TypeError();
    }
    parsed = new URL(url);
  } catch {
    throw new TypeError(
      'The url option must be an absolute http or https URL, such as "https://orvano.example.com", or "/".',
    );
  }

  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
    throw new TypeError("The url option must use http or https.");
  }
  if (
    parsed.search !== "" ||
    parsed.hash !== "" ||
    parsed.username !== "" ||
    parsed.password !== ""
  ) {
    throw new TypeError(
      "The url option must have no query, fragment or user info.",
    );
  }

  return (parsed.origin + parsed.pathname).replace(/\/+$/, "");
}

/** Checks a project ID option. */
export function checkProject(project: unknown, name = "project"): string {
  if (typeof project !== "string" || !/^prj_[0-9a-z]+$/.test(project)) {
    throw new TypeError(
      `The ${name} option must be a project ID, such as "prj_01hzy...".`,
    );
  }

  return project;
}

/** Checks `retries`: a whole number from 0 to 10. */
export function checkRetries(retries: unknown): number {
  if (retries === undefined) {
    return defaultRetries;
  }
  if (
    typeof retries !== "number" ||
    !Number.isInteger(retries) ||
    retries < 0 ||
    retries > 10
  ) {
    throw new TypeError(
      "The retries option must be a whole number from 0 to 10.",
    );
  }

  return retries;
}

/** Checks `timeout`: whole milliseconds from 0 to 600000, where 0 means none. */
export function checkTimeout(timeout: unknown): number {
  if (timeout === undefined) {
    return defaultTimeout;
  }
  if (
    typeof timeout !== "number" ||
    !Number.isInteger(timeout) ||
    timeout < 0 ||
    timeout > 600_000
  ) {
    throw new TypeError(
      "The timeout option must be a whole number of milliseconds from 0 to 600000.",
    );
  }

  return timeout;
}

/** Checks `fetch`, or answers the global one. */
export function checkFetch(fetchFn: unknown): typeof globalThis.fetch {
  if (fetchFn === undefined) {
    if (typeof globalThis.fetch !== "function") {
      throw new TypeError(
        "This runtime has no fetch; pass one as the fetch option.",
      );
    }
    // Called through a wrapper, so a browser's fetch never runs with the wrong `this`.
    return (input, init) => globalThis.fetch(input, init);
  }
  if (typeof fetchFn !== "function") {
    throw new TypeError("The fetch option must be a function.");
  }

  return fetchFn as typeof globalThis.fetch;
}

/** Checks the `webSocket` option (spec 0048): a WebSocket class, or nothing for `globalThis.WebSocket`. */
export function checkWebSocket(
  webSocket: unknown,
): WebSocketConstructor | undefined {
  if (webSocket === undefined) {
    return undefined;
  }
  if (typeof webSocket !== "function") {
    throw new TypeError(
      "The webSocket option must be a WebSocket class, such as the ws package's WebSocket.",
    );
  }
  return webSocket as WebSocketConstructor;
}
