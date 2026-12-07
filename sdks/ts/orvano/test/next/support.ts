// Fakes for the Next.js helper tests: a cookie jar, a request scope, access tokens with an `exp` claim, and token
// bodies with a session end.

import type { RequestScope } from "../../src/next/server-client.ts";
import type { SessionCookieOptions } from "../../src/next/cookies.ts";

export { FakeFetch, json, problem, project, url } from "../core/fake-fetch.ts";

export const accessName = "__Host-orvano_access";
export const refreshName = "__Host-orvano_refresh";

/** A cookie jar that records every write, and refuses writes like a Server Component when `readOnly`. */
export class Jar {
  readonly values = new Map<string, string>();
  readonly writes: {
    name: string;
    value: string;
    options: SessionCookieOptions;
  }[] = [];
  readOnly = false;

  constructor(initial: Record<string, string> = {}) {
    for (const [name, value] of Object.entries(initial)) {
      this.values.set(name, value);
    }
  }

  get(name: string): { value: string } | undefined {
    const value = this.values.get(name);
    return value === undefined ? undefined : { value };
  }

  set(name: string, value: string, options: SessionCookieOptions): void {
    if (this.readOnly) {
      throw new Error(
        "Cookies can only be modified in a Server Action or Route Handler.",
      );
    }
    this.writes.push({ name, value, options });
    if (options.maxAge === 0) {
      this.values.delete(name);
    } else {
      this.values.set(name, value);
    }
  }
}

/** A request scope over a jar, with a browser `User-Agent`. */
export function scope(
  jar: Jar,
  userAgent: string | null = "Mozilla/5.0 Test",
): RequestScope {
  return {
    cookies: () => Promise.resolve(jar),
    userAgent: () => Promise.resolve(userAgent),
  };
}

function base64url(text: string): string {
  return btoa(text).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

let counter = 0;

/** An access token whose `exp` is `seconds` from now. */
export function jwt(seconds: number): string {
  counter++;
  const header = base64url(JSON.stringify({ alg: "EdDSA", typ: "JWT" }));
  const payload = base64url(
    JSON.stringify({
      sub: "usr_1",
      jti: `t${counter}`,
      exp: Math.floor(Date.now() / 1000) + seconds,
    }),
  );
  return `${header}.${payload}.sig`;
}

export const user = {
  id: "usr_1",
  email: "a@example.com",
  email_verified: true,
};

/** A user session as `auth.getSession` answers it. */
export function userSession(id = "uss_1"): Record<string, unknown> {
  return {
    id,
    user_id: user.id,
    sign_in_method: "password",
    ip: "203.0.113.7",
    user_agent: "Mozilla/5.0 Test",
    created_at: new Date().toISOString(),
    last_refreshed_at: new Date().toISOString(),
    idle_expires_at: new Date(Date.now() + 7 * 86_400_000).toISOString(),
    expires_at: new Date(Date.now() + 30 * 86_400_000).toISOString(),
  };
}

/** A spec 0016 token body: a 900 second access token and a session that ends in 30 days. */
export function tokenBody(
  options: { expiresIn?: number; session?: string } = {},
): {
  access_token: string;
  refresh_token: string;
  expires_in: number;
  token_type: string;
  access_token_expires_at: string;
  session: Record<string, unknown>;
  user: typeof user;
} {
  counter++;
  const expiresIn = options.expiresIn ?? 900;
  return {
    access_token: jwt(expiresIn),
    token_type: "Bearer",
    expires_in: expiresIn,
    access_token_expires_at: new Date(
      Date.now() + expiresIn * 1000,
    ).toISOString(),
    refresh_token: `orr_${counter}`,
    session: userSession(options.session),
    user,
  };
}

/** Clears the refresh registry shared through `globalThis` between tests. */
export function resetRefreshRegistry(): void {
  Reflect.deleteProperty(globalThis, Symbol.for("orvano.next.refresh"));
}
