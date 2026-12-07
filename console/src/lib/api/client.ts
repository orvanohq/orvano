import { OrvanoApiError, OrvanoNetworkError } from "orvano";

/** Whether an error means "Orvano cannot answer right now": no answer, `503` or `429`. */
export function isUnreachable(error: unknown): boolean {
  return (
    error instanceof OrvanoNetworkError ||
    (error instanceof OrvanoApiError &&
      (error.status === 503 || error.status === 429))
  );
}

/** Whether an error is the `401` of a request with no valid session. */
export function isSignedOut(error: unknown): boolean {
  return error instanceof OrvanoApiError && error.status === 401;
}

let csrfToken: string | null = null;
let onSignedOut: (() => void) | null = null;
let onAccessChanged: (() => void) | null = null;

/** The CSRF token of the cached session, sent as `Orvano-Csrf` on every change. Set from the session read. */
export function setCsrfToken(token: string | null) {
  csrfToken = token;
}

/** The CSRF token the transport sends, or `null` before a session read gave one. */
export function currentCsrfToken(): string | null {
  return csrfToken;
}

/** Called on any `401`, so the session gate drops the cached session and leads to sign in. */
export function setSignedOutHandler(handler: (() => void) | null) {
  onSignedOut = handler;
}

/**
 * Called on a `403` `auth.role_required` or `auth.forbidden` (spec 0011): the role may have changed since the session
 * was read, so the gate reads it again and the rail and controls follow the new role.
 */
export function setAccessChangedHandler(handler: (() => void) | null) {
  onAccessChanged = handler;
}

/**
 * What every failed call does before its error reaches the caller (spec 0019, AC-18): a `401` forgets the CSRF token
 * and drops the cached session; a `403` `auth.role_required` or `auth.forbidden` reads the session again.
 */
export function noticeFailure(error: unknown) {
  if (!(error instanceof OrvanoApiError)) {
    return;
  }
  if (error.status === 401) {
    csrfToken = null;
    onSignedOut?.();
  }
  if (
    error.status === 403 &&
    (error.code === "auth.role_required" || error.code === "auth.forbidden")
  ) {
    onAccessChanged?.();
  }
}

/** A wait in words, for `Retry-After`: "about 15 minutes", "12 seconds". */
export function waitInWords(seconds: number): string {
  if (seconds >= 90) {
    return `about ${Math.ceil(seconds / 60)} minutes`;
  }
  if (seconds >= 60) {
    return "about a minute";
  }
  return seconds === 1 ? "1 second" : `${seconds} seconds`;
}
