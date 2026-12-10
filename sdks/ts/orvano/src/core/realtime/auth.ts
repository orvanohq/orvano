// Where a realtime client gets its credential (spec 0048, *Decision*): the user session, the Next.js browser client,
// or a fixed server key or agent token.

/** A change of the credential source: what happened, and who it now stands for. */
export type RealtimeAuthChange = {
  /**
   * `refreshed`: the same session got a new token. `signed_in` and `signed_out`: the session changed (a new caller).
   * `updated`: the user's record changed and the token did not.
   */
  readonly kind: "refreshed" | "signed_in" | "signed_out" | "updated";
  /** The signed in user's ID, or `null` for a guest. */
  readonly userId: string | null;
};

/** The credential source of a realtime client. */
export interface RealtimeAuth {
  /** The credential for an `auth` message, or `null` for a guest. May refresh first; may throw a network error. */
  token(): Promise<string | null>;
  /**
   * A credential to use instead of `current`, which the server refused with `code` or which is about to run out.
   * Answers the source's newer credential when it holds one, else refreshes; answers `current` itself when there is
   * no other (a key), and `null` when the user is now signed out. May throw a network error.
   */
  renew(current: string | null, code: string): Promise<string | null>;
  /** Calls `listener` on every change of the source. Answers a function that removes it. */
  onChange(listener: (change: RealtimeAuthChange) => void): () => void;
}

/** The source of a server key or agent token: one credential, never renewed. */
export function fixedAuth(secret: string): RealtimeAuth {
  return {
    token: () => Promise.resolve(secret),
    renew: () => Promise.resolve(secret),
    onChange: () => () => undefined,
  };
}
