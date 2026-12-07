// The two session cookies of spec 0016's contract (spec 0023, AC-2): names, attributes, writes and deletes, and the
// forwarded `cookie` request header the proxy rewrites.

import type { UserTokens } from "../generated/client/models.ts";

/** The access token cookie. */
export const accessCookie = "__Host-orvano_access";
/** The refresh token cookie. */
export const refreshCookie = "__Host-orvano_refresh";

/** The attributes of both cookies. */
export type SessionCookieOptions = {
  readonly httpOnly: true;
  readonly secure: true;
  readonly sameSite: "lax";
  readonly path: "/";
  readonly maxAge: number;
};

/** Anything that sets a cookie: `cookies()` in a Server Action or Route Handler, or `NextResponse.cookies`. */
export interface CookieWriter {
  set(name: string, value: string, options: SessionCookieOptions): unknown;
}

/** Anything that reads a cookie: `cookies()`, or `NextRequest.cookies`. */
export interface CookieReader {
  get(name: string): { readonly value: string } | undefined;
}

/** A token body as the session credential sees it. */
export type TokenPair = Pick<UserTokens, "expires_in" | "session"> & {
  readonly access_token: string;
  readonly refresh_token: string;
};

/** The attributes for a cookie that lives `maxAge` seconds. */
export function cookieOptions(maxAge: number): SessionCookieOptions {
  return {
    httpOnly: true,
    secure: true,
    sameSite: "lax",
    path: "/",
    maxAge: Math.max(0, Math.floor(maxAge)),
  };
}

/** Seconds from now until the session's absolute end, at least 0. */
export function refreshMaxAge(
  sessionExpiresAt: string,
  now = Date.now(),
): number {
  const end = Date.parse(sessionExpiresAt);
  return Number.isFinite(end) ? Math.max(0, Math.floor((end - now) / 1000)) : 0;
}

/** Writes both cookies from a token body. */
export function writePair(writer: CookieWriter, tokens: TokenPair): void {
  writer.set(
    accessCookie,
    tokens.access_token,
    cookieOptions(tokens.expires_in),
  );
  writer.set(
    refreshCookie,
    tokens.refresh_token,
    cookieOptions(refreshMaxAge(tokens.session.expires_at)),
  );
}

/** Deletes both cookies: empty, `Max-Age=0`, the same attributes. */
export function deletePair(writer: CookieWriter): void {
  writer.set(accessCookie, "", cookieOptions(0));
  writer.set(refreshCookie, "", cookieOptions(0));
}

/** The two cookie values a reader holds; an empty value counts as missing. */
export function readPair(reader: CookieReader): {
  access: string | undefined;
  refresh: string | undefined;
} {
  return {
    access: reader.get(accessCookie)?.value || undefined,
    refresh: reader.get(refreshCookie)?.value || undefined,
  };
}

/**
 * A `cookie` request header with both session cookies replaced: by `pair`'s values, or removed when `pair` is
 * `null`. Every other cookie keeps its place and text.
 */
export function cookieHeaderWith(
  header: string | null,
  pair: { readonly access: string; readonly refresh: string } | null,
): string {
  const kept = (header ?? "")
    .split(";")
    .map((part) => part.trim())
    .filter((part) => {
      if (part === "") {
        return false;
      }
      const name = part.split("=", 1)[0]?.trim();
      return name !== accessCookie && name !== refreshCookie;
    });
  if (pair !== null) {
    kept.push(
      `${accessCookie}=${encodeURIComponent(pair.access)}`,
      `${refreshCookie}=${encodeURIComponent(pair.refresh)}`,
    );
  }
  return kept.join("; ");
}
