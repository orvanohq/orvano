// The one refresh the proxy and the token route share (spec 0023, AC-7, AC-8, AC-9): a time budget with the core's
// retry rules, one call per refresh token in flight per process, and a short memo after a failure.

import { createTransport } from "../core/create-transport.ts";
import {
  backoff,
  isRetryable,
  maxRetryAfterSeconds,
  sleep,
} from "../core/create-transport.ts";
import { OrvanoApiError, OrvanoNetworkError } from "../core/errors.ts";
import { isTokenBody } from "../core/session.ts";
import { AuthService } from "../generated/client/services/auth.ts";
import type { UserTokens } from "../generated/client/models.ts";
import type { TokenPair } from "./cookies.ts";

/** What a refresh ended in. */
export type RefreshOutcome =
  | {
      readonly kind: "refreshed";
      readonly tokens: TokenPair & Pick<UserTokens, "user">;
    }
  /** Orvano ended the session: the cookies go. */
  | { readonly kind: "ended"; readonly code: string }
  /** No answer or an answer that proves nothing: the cookies stay. */
  | { readonly kind: "failed"; readonly error: unknown };

/** The refresh codes that end the session for good. */
export const signOutCodes: ReadonlySet<string> = new Set([
  "auth.refresh_token_invalid",
  "auth.refresh_token_reused",
  "auth.session_ended",
]);

/** The proxy's budget: a navigation should not wait long on a slow Orvano. */
export const proxyBudgetMs = 3_000;
/** The token route's budget, as the core's refresh (spec 0019, AC-10), inside the server's 10 second grace. */
export const routeBudgetMs = 8_000;
/** How long a process skips refreshing a refresh token after a failure that ended nothing. */
export const failureMemoMs = 5_000;

type Registry = {
  readonly inFlight: Map<string, Promise<RefreshOutcome>>;
  readonly failedUntil: Map<string, number>;
};

const registryKey = Symbol.for("orvano.next.refresh");

/** Kept on `globalThis`, so the proxy and route handler bundles of one process share it. */
function registry(): Registry {
  const g = globalThis as { [registryKey]?: Registry };
  g[registryKey] ??= { inFlight: new Map(), failedUntil: new Map() };
  return g[registryKey];
}

/** What a refresh needs. */
export type RefreshInput = {
  readonly url: string;
  readonly project: string;
  readonly fetch: typeof globalThis.fetch;
  readonly refreshToken: string;
  /** The browser's `User-Agent`, forwarded so the session records the user's device. */
  readonly userAgent: string | null;
  /** The forwarding headers for the end user's address (spec 0026), or none. */
  readonly forwarded: Readonly<Record<string, string>>;
  readonly budgetMs: number;
};

/** Refreshes once for this refresh token in this process; concurrent callers share the call. Never throws. */
export function refreshTokens(input: RefreshInput): Promise<RefreshOutcome> {
  const { inFlight, failedUntil } = registry();
  const key = `${input.url}\n${input.project}\n${input.refreshToken}`;

  const now = Date.now();
  const memo = failedUntil.get(key);
  if (memo !== undefined) {
    if (memo > now) {
      return Promise.resolve({
        kind: "failed",
        error: new OrvanoNetworkError(
          "auth.refresh_session",
          false,
          new Error("A refresh of this session failed moments ago."),
        ),
      });
    }
    failedUntil.delete(key);
  }

  const running = inFlight.get(key);
  if (running !== undefined) {
    return running;
  }

  const call = attempt(input)
    .then((outcome) => {
      if (outcome.kind === "failed") {
        const until = Date.now() + failureMemoMs;
        for (const [other, end] of failedUntil) {
          if (end <= Date.now()) {
            failedUntil.delete(other);
          }
        }
        failedUntil.set(key, until);
      }
      return outcome;
    })
    .finally(() => {
      inFlight.delete(key);
    });
  inFlight.set(key, call);
  return call;
}

async function attempt(input: RefreshInput): Promise<RefreshOutcome> {
  const started = Date.now();
  for (let tries = 1; ; tries++) {
    const remaining = input.budgetMs - (Date.now() - started);
    try {
      const auth = new AuthService(
        createTransport({
          url: input.url,
          project: input.project,
          fetch: input.fetch,
          retries: 0,
          timeout: Math.max(1, remaining),
          credential: {
            headers: () =>
              input.userAgent === null
                ? { ...input.forwarded }
                : {
                    ...input.forwarded,
                    "User-Agent": input.userAgent.slice(0, 512),
                  },
          },
        }),
      );
      const tokens = await auth.refreshSession({
        refresh_token: input.refreshToken,
      });
      if (!isTokenBody(tokens)) {
        return {
          kind: "failed",
          error: new Error("The refresh answer held no tokens."),
        };
      }
      return { kind: "refreshed", tokens };
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.status === 401 &&
        signOutCodes.has(error.code)
      ) {
        return { kind: "ended", code: error.code };
      }

      const retryable =
        error instanceof OrvanoNetworkError ||
        (error instanceof OrvanoApiError && isRetryable(error, false));
      const retryAfter =
        error instanceof OrvanoApiError ? error.retryAfter : null;
      const wait = retryAfter !== null ? retryAfter * 1000 : backoff(tries);
      if (
        !retryable ||
        (retryAfter !== null && retryAfter > maxRetryAfterSeconds) ||
        Date.now() - started + wait >= input.budgetMs
      ) {
        return { kind: "failed", error };
      }
      await sleep(wait);
    }
  }
}
