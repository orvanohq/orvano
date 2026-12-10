// The user session of a `createClient` client (spec 0019, AC-8 to AC-12): the credential that adds the access token,
// stores sessions from sign in answers, refreshes them and signs out locally when they end.

import { AuthService } from "../generated/client/services/auth.ts";
import type {
  User,
  UserSession,
  UserTokens,
} from "../generated/client/models.ts";
import {
  backoff,
  isRetryable,
  maxRetryAfterSeconds,
  sleep,
  untilAborted,
  type Credential,
  type CredentialHeaders,
} from "./create-transport.ts";
import { OrvanoApiError, OrvanoNetworkError } from "./errors.ts";
import type { RealtimeAuth } from "./realtime/auth.ts";
import { browserGlobals } from "./runtime.ts";
import { storeKey, type SessionStore } from "./store.ts";
import type { ApiCall, CallOptions, Transport } from "./transport.ts";

/** What `session.get()` shows: the user, the session and when the access token runs out. Never a token. */
export type SessionState = {
  readonly user: User;
  readonly session: UserSession;
  readonly accessTokenExpiresAt: Date;
};

/** Why a session was signed out locally. */
export type SignOutReason =
  | "signed_out"
  | "session_ended"
  | "refresh_token_invalid"
  | "refresh_token_reused"
  | "cleared"
  | "other_tab";

/** What `session.onChange` listeners get. */
export type SessionEvent =
  | {
      readonly type: "signed_in" | "refreshed" | "updated";
      readonly session: SessionState;
    }
  | {
      readonly type: "signed_out";
      readonly session: null;
      readonly reason: SignOutReason;
    };

/** The session helpers of a user client, `client.session`. */
export interface OrvanoSession {
  /** The signed in user and session, or `null`. Reads the store on first use; sends nothing. */
  get(): Promise<SessionState | null>;
  /** The access token, refreshed first when it has under 60 seconds left, or `null` with no session. */
  getAccessToken(options?: CallOptions): Promise<string | null>;
  /** Calls `listener` on every change. Answers a function that removes it. */
  onChange(listener: (event: SessionEvent) => void): () => void;
  /** Forgets the session on this device only; sends nothing. To end it on the server, call `auth.endSession()`. */
  clear(): Promise<void>;
}

/** What the store holds (version 1). */
type Stored = {
  readonly v: 1;
  readonly access_token: string;
  /** Local time, in ms since the epoch, when the access token runs out. */
  readonly access_expires_at: number;
  readonly refresh_token: string;
  readonly session: UserSession;
  readonly user: User;
};

/** Refresh a token with less than this left before using it. */
export const refreshMarginMs = 60_000;

/** All of one refresh, every attempt and wait, fits in this, inside the server's 10 second reuse grace. */
export const refreshBudgetMs = 8_000;

/** The longest wait for the cross tab refresh lock. */
const lockWaitMs = 8_000;

const signOutCodes: ReadonlyMap<string, SignOutReason> = new Map([
  ["auth.refresh_token_invalid", "refresh_token_invalid"],
  ["auth.refresh_token_reused", "refresh_token_reused"],
  ["auth.session_ended", "session_ended"],
]);

/** The operation IDs the session reads answers of. A unit test checks each exists in the generated client. */
export const sessionOperations = {
  refresh: "auth.refresh_session",
  endSession: "auth.end_session",
  endSessions: "auth.end_sessions",
  getSession: "auth.get_session",
  verifyEmail: "auth.verify_email",
} as const;

/** Whether an answer is a new session: both tokens, `expires_in`, `session` and `user` (spec 0016's token body). */
export function isTokenBody(
  body: unknown,
): body is UserTokens & { access_token: string; refresh_token: string } {
  if (typeof body !== "object" || body === null) {
    return false;
  }
  const b = body as Record<string, unknown>;
  return (
    typeof b.access_token === "string" &&
    typeof b.refresh_token === "string" &&
    typeof b.expires_in === "number" &&
    hasStringId(b.session) &&
    hasStringId(b.user)
  );
}

function hasStringId(value: unknown): boolean {
  return (
    typeof value === "object" &&
    value !== null &&
    typeof (value as { id?: unknown }).id === "string"
  );
}

function parseStored(text: string | null): Stored | null {
  if (text === null || text === "") {
    return null;
  }
  try {
    const value = JSON.parse(text) as Partial<Stored>;
    if (
      value.v === 1 &&
      typeof value.access_token === "string" &&
      typeof value.refresh_token === "string" &&
      typeof value.access_expires_at === "number" &&
      hasStringId(value.session) &&
      hasStringId(value.user)
    ) {
      return value as Stored;
    }
  } catch {
    // Falls through: not a session.
  }

  return null;
}

function toState(stored: Stored): SessionState {
  return {
    user: stored.user,
    session: stored.session,
    accessTokenExpiresAt: new Date(stored.access_expires_at),
  };
}

function fromTokens(
  tokens: UserTokens & { access_token: string; refresh_token: string },
): Stored {
  return {
    v: 1,
    access_token: tokens.access_token,
    access_expires_at: Date.now() + tokens.expires_in * 1000,
    refresh_token: tokens.refresh_token,
    session: tokens.session,
    user: tokens.user,
  };
}

/** The options of a `SessionManager`. */
export type SessionManagerOptions = {
  readonly project: string;
  readonly store: SessionStore;
  /** Listen for `storage` events: only for the default `localStorage` in a browser page. */
  readonly watchOtherTabs: boolean;
  /** A transport with no credential and no retries whose attempts end after `timeoutMs`, for the refresh call. */
  readonly refreshTransport: (timeoutMs: number) => Transport;
};

/** The session credential and `client.session`. */
export class SessionManager implements Credential, OrvanoSession {
  readonly #key: string;
  readonly #lockName: string;
  readonly #store: SessionStore;
  readonly #refreshTransport: (timeoutMs: number) => Transport;
  readonly #listeners = new Set<(event: SessionEvent) => void>();
  readonly #sent = new WeakMap<ApiCall, string>();
  #current: Stored | null = null;
  #loading: Promise<void> | undefined;
  #refreshing: Promise<Stored | null> | undefined;
  /** Moves on every sign in, sign out, `clear()` and `storage` event; a refresh started before a move drops its result. */
  #generation = 0;
  #onStorage:
    | ((event: { key: string | null; newValue: string | null }) => void)
    | undefined;

  constructor(options: SessionManagerOptions) {
    this.#key = storeKey(options.project);
    this.#lockName = `orvano.refresh.${options.project}`;
    this.#store = options.store;
    this.#refreshTransport = options.refreshTransport;

    const g = browserGlobals();
    if (options.watchOtherTabs && typeof g.addEventListener === "function") {
      this.#onStorage = (event) => {
        this.#otherTab(event);
      };
      (
        g.addEventListener as (
          type: string,
          listener: (event: never) => void,
        ) => void
      )("storage", this.#onStorage);
    }
  }

  // ---- OrvanoSession

  async get(): Promise<SessionState | null> {
    await this.#load();
    return this.#current === null ? null : toState(this.#current);
  }

  async getAccessToken(options?: CallOptions): Promise<string | null> {
    await this.#load();
    const current = await untilAborted(this.#fresh(), options?.signal);
    return current?.access_token ?? null;
  }

  onChange(listener: (event: SessionEvent) => void): () => void {
    this.#listeners.add(listener);
    return () => {
      this.#listeners.delete(listener);
    };
  }

  async clear(): Promise<void> {
    await this.#load();
    await this.#signOut("cleared");
  }

  /** Removes the `storage` listener and every `onChange` listener. */
  dispose(): void {
    const g = browserGlobals();
    if (
      this.#onStorage !== undefined &&
      typeof g.removeEventListener === "function"
    ) {
      (
        g.removeEventListener as (
          type: string,
          listener: (event: never) => void,
        ) => void
      )("storage", this.#onStorage);
    }
    this.#onStorage = undefined;
    this.#listeners.clear();
  }

  // ---- Realtime (spec 0048)

  /** The session as the realtime client's credential source (AC-6, AC-8). */
  realtimeAuth(): RealtimeAuth {
    return {
      token: () => this.getAccessToken(),
      renew: async (current) => {
        await this.#load();
        const held = this.#current;
        if (held === null) {
          return null;
        }
        // A newer token than the refused one is enough; otherwise refresh (a session that cannot signs out).
        const next =
          held.access_token !== current
            ? await this.#fresh()
            : await this.#refresh();
        return next?.access_token ?? null;
      },
      onChange: (listener) =>
        this.onChange((event) => {
          listener(
            event.session === null
              ? { kind: "signed_out", userId: null }
              : { kind: event.type, userId: event.session.user.id },
          );
        }),
    };
  }

  // ---- Credential

  async headers(call: ApiCall): Promise<CredentialHeaders> {
    if (!call.authenticated) {
      return {};
    }
    await this.#load();
    const current = await this.#fresh();
    if (current === null) {
      return {};
    }

    this.#sent.set(call, current.access_token);
    return { Authorization: `Bearer ${current.access_token}` };
  }

  async recover(error: OrvanoApiError, call: ApiCall): Promise<boolean> {
    const sent = this.#sent.get(call);
    if (sent === undefined) {
      return false;
    }

    if (
      error.code === "auth.token_expired" ||
      error.code === "auth.token_invalid"
    ) {
      if (this.#current === null) {
        return false;
      }
      if (this.#current.access_token !== sent) {
        return true;
      }
      return (await this.#refresh()) !== null;
    }

    if (error.code === "auth.session_ended") {
      return (
        this.#current !== null &&
        (await this.#ended("session_ended", this.#current.refresh_token))
      );
    }

    return false;
  }

  async observe(call: ApiCall, body: unknown): Promise<void> {
    if (isTokenBody(body)) {
      await this.#load();
      await this.#set(fromTokens(body), "signed_in");
      return;
    }

    switch (call.operation) {
      case sessionOperations.endSession:
      case sessionOperations.endSessions:
        await this.#signOut("signed_out");
        return;
      case sessionOperations.getSession: {
        const answer = body as
          { session?: UserSession; user?: User } | undefined;
        if (
          this.#current !== null &&
          answer?.session?.id === this.#current.session.id &&
          answer.user !== undefined
        ) {
          await this.#set(
            { ...this.#current, session: answer.session, user: answer.user },
            "updated",
          );
        }
        return;
      }
      case sessionOperations.verifyEmail: {
        const user = body as User | undefined;
        if (this.#current !== null && user?.id === this.#current.user.id) {
          await this.#set({ ...this.#current, user }, "updated");
        }
        return;
      }
      default:
        return;
    }
  }

  // ---- State

  #load(): Promise<void> {
    this.#loading ??= this.#read().then((stored) => {
      // A sign in that landed before the first read wins over what the store held.
      if (this.#generation === 0) {
        this.#current = stored;
      }
    });
    return this.#loading;
  }

  async #read(): Promise<Stored | null> {
    let text: string | null;
    try {
      text = await this.#store.getItem(this.#key);
    } catch {
      return null;
    }
    const stored = parseStored(text);
    if (stored === null && text !== null) {
      await this.#remove();
    }

    return stored;
  }

  async #write(stored: Stored): Promise<void> {
    try {
      await this.#store.setItem(this.#key, JSON.stringify(stored));
    } catch {
      // The store is full, blocked or locked: the session lives in memory for this client.
    }
  }

  async #remove(): Promise<void> {
    try {
      await this.#store.removeItem(this.#key);
    } catch {
      // Memory is already clear, which is what this client uses.
    }
  }

  /** Persists, then switches memory, then tells listeners. */
  async #set(
    stored: Stored,
    type: "signed_in" | "refreshed" | "updated",
  ): Promise<void> {
    await this.#write(stored);
    this.#generation++;
    this.#current = stored;
    this.#emit({ type, session: toState(stored) });
  }

  async #signOut(reason: SignOutReason): Promise<void> {
    const had = this.#current !== null;
    this.#generation++;
    this.#current = null;
    await this.#remove();
    if (had) {
      this.#emit({ type: "signed_out", session: null, reason });
    }
  }

  /**
   * The session holding `refreshToken` ended on the server: adopt another client's newer session from the store, or
   * sign out. Answers whether a session was adopted.
   */
  async #ended(reason: SignOutReason, refreshToken: string): Promise<boolean> {
    const stored = await this.#read();
    if (stored !== null && stored.refresh_token !== refreshToken) {
      this.#adopt(stored);
      return true;
    }

    await this.#signOut(reason);
    return false;
  }

  #adopt(stored: Stored): void {
    const type =
      this.#current?.session.id === stored.session.id
        ? "refreshed"
        : "signed_in";
    this.#generation++;
    this.#current = stored;
    this.#emit({ type, session: toState(stored) });
  }

  /** The session with an access token good for at least a minute, refreshing when needed. */
  async #fresh(): Promise<Stored | null> {
    const current = this.#current;
    if (
      current === null ||
      current.access_expires_at - Date.now() >= refreshMarginMs
    ) {
      return current;
    }

    try {
      return await this.#refresh();
    } catch (error) {
      // A refresh that could not reach the server: the old token still works until it runs out.
      const still = this.#current;
      if (
        still !== null &&
        still.access_expires_at > Date.now() &&
        (error instanceof OrvanoNetworkError ||
          (error instanceof OrvanoApiError && isRetryable(error, false)))
      ) {
        return still;
      }
      throw error;
    }
  }

  /** One refresh at a time per client; every caller shares it. */
  #refresh(): Promise<Stored | null> {
    this.#refreshing ??= this.#withLock(() => this.#refreshOnce()).finally(
      () => {
        this.#refreshing = undefined;
      },
    );
    return this.#refreshing;
  }

  async #withLock<T>(work: () => Promise<T>): Promise<T> {
    const locks = browserGlobals().navigator?.locks as
      | {
          request?: (
            name: string,
            options: { signal: AbortSignal },
            callback: () => Promise<T>,
          ) => Promise<T>;
        }
      | undefined;
    if (typeof locks?.request !== "function") {
      return work();
    }

    const controller = new AbortController();
    const timer = setTimeout(() => {
      controller.abort();
    }, lockWaitMs);
    // An object, so the check after the callback sees what the callback set.
    const lock = { granted: false };
    try {
      return await locks.request(
        this.#lockName,
        { signal: controller.signal },
        () => {
          lock.granted = true;
          clearTimeout(timer);
          return work();
        },
      );
    } catch (error) {
      if (!lock.granted) {
        // Not granted in time (or locks refused): go on without it; the server's grace covers a race.
        return await work();
      }
      throw error;
    } finally {
      clearTimeout(timer);
    }
  }

  async #refreshOnce(): Promise<Stored | null> {
    const generation = this.#generation;

    // Another tab or client may have refreshed already: adopt its session when it is fresh.
    let base = this.#current;
    const stored = await this.#read();
    if (stored !== null && stored.refresh_token !== base?.refresh_token) {
      if (stored.access_expires_at - Date.now() >= refreshMarginMs) {
        this.#adopt(stored);
        return stored;
      }
      // Another client's session, also near its end: refresh that one, since ours may be rotated away already.
      base = stored;
    }
    if (base === null) {
      return null;
    }

    const started = Date.now();
    for (let attempt = 1; ; attempt++) {
      const remaining = refreshBudgetMs - (Date.now() - started);
      try {
        const auth = new AuthService(
          this.#refreshTransport(Math.max(1, remaining)),
        );
        const tokens = await auth.refreshSession({
          refresh_token: base.refresh_token,
        });
        if (!isTokenBody(tokens)) {
          throw new OrvanoNetworkError(
            sessionOperations.refresh,
            false,
            new Error("The refresh answer held no tokens."),
          );
        }
        if (this.#generation !== generation) {
          // Signed out, cleared or replaced while this ran: never store an ended session again.
          return this.#current;
        }
        await this.#set(fromTokens(tokens), "refreshed");
        return this.#current;
      } catch (error) {
        if (error instanceof OrvanoApiError) {
          const reason = signOutCodes.get(error.code);
          if (error.status === 401 && reason !== undefined) {
            if (this.#generation !== generation) {
              return this.#current;
            }
            if (await this.#ended(reason, base.refresh_token)) {
              return this.#current;
            }
            throw error;
          }
        }

        const retryable =
          error instanceof OrvanoNetworkError ||
          (error instanceof OrvanoApiError && isRetryable(error, false));
        const retryAfter =
          error instanceof OrvanoApiError ? error.retryAfter : null;
        const wait = retryAfter !== null ? retryAfter * 1000 : backoff(attempt);
        const elapsed = Date.now() - started;
        if (
          !retryable ||
          (retryAfter !== null && retryAfter > maxRetryAfterSeconds) ||
          elapsed + wait >= refreshBudgetMs
        ) {
          throw error;
        }
        await sleep(wait);
      }
    }
  }

  #otherTab(event: { key: string | null; newValue: string | null }): void {
    if (event.key !== null && event.key !== this.#key) {
      return;
    }

    const next = event.key === null ? null : parseStored(event.newValue);
    const before = this.#current;
    this.#generation++;
    this.#current = next;
    if (next === null) {
      if (before !== null) {
        this.#emit({ type: "signed_out", session: null, reason: "other_tab" });
      }
      return;
    }

    const type =
      before === null || before.session.id !== next.session.id
        ? "signed_in"
        : before.access_token !== next.access_token
          ? "refreshed"
          : "updated";
    this.#emit({ type, session: toState(next) });
  }

  #emit(event: SessionEvent): void {
    for (const listener of [...this.#listeners]) {
      try {
        listener(event);
      } catch (error) {
        // One listener failing does not stop the others; the error still surfaces, as EventTarget does.
        queueMicrotask(() => {
          throw error;
        });
      }
    }
  }
}
