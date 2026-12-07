// Reads an access token's `exp` claim without checking its signature (spec 0023, AC-7). It only decides when to
// refresh; Orvano verifies every token it receives.

/** The margin before expiry at which the helpers refresh, as spec 0016 gave the middleware. */
export const refreshMarginMs = 60_000;

/** The access token's expiry in milliseconds since the epoch, or `null` when its payload cannot be read. */
export function accessExpiry(token: string): number | null {
  const payload = token.split(".")[1];
  if (payload === undefined || payload === "") {
    return null;
  }
  try {
    const base64 = payload.replace(/-/g, "+").replace(/_/g, "/");
    const padded = base64 + "=".repeat((4 - (base64.length % 4)) % 4);
    const claims = JSON.parse(atob(padded)) as { exp?: unknown };
    return typeof claims.exp === "number" && Number.isFinite(claims.exp)
      ? claims.exp * 1000
      : null;
  } catch {
    return null;
  }
}

/** Whether the access token has at least the refresh margin left. An unreadable token is never fresh. */
export function isFresh(token: string | undefined, now = Date.now()): boolean {
  if (token === undefined) {
    return false;
  }
  const expiry = accessExpiry(token);
  return expiry !== null && expiry - now >= refreshMarginMs;
}

/** Whole seconds left on the access token, at least 0; 0 when it cannot be read. */
export function secondsLeft(token: string, now = Date.now()): number {
  const expiry = accessExpiry(token);
  return expiry === null ? 0 : Math.max(0, Math.floor((expiry - now) / 1000));
}
