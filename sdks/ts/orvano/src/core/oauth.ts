// Google and Apple sign in for a user client (spec 0022, AC-17): `startOAuth` and the verifier it keeps for
// `handleEmailLink`.

import type { AuthService } from "../generated/client/services/auth.ts";
import { browserGlobals } from "./runtime.ts";
import type { SessionStore } from "./store.ts";

/** The options of `startOAuth`. */
export type StartOAuthOptions = {
  /** `"google"` or `"apple"`. */
  readonly provider: string;
  /** The page of your app the sign in ends on, on one of the project's web platforms. It calls `handleEmailLink`. */
  readonly redirectUrl: string | URL;
  /** Whether the sign in may create a user. Default `true`. */
  readonly createUser?: boolean;
  /** Whether to send the browser to the provider. Default `true` in a browser page; `false` answers the address instead. */
  readonly navigate?: boolean;
};

/** What `startOAuth` answers. */
export type OAuthStartResult = {
  /** The provider's sign in page. It holds a one time secret: open it, never log or share it. */
  readonly authorizationUrl: string;
  /** When the sign in stops working if the person has not come back from the provider. */
  readonly expiresAt: string;
};

/** The verifier a started sign in keeps until its page lands. */
export type KeptVerifier = {
  readonly provider: string;
  readonly verifier: string;
};

/** The store key of a project's kept verifier. */
export function oauthKey(project: string): string {
  return `orvano.oauth.${project}`;
}

/** Keeps one verifier per project in the client's store. */
export class OAuthVerifiers {
  readonly #store: SessionStore;
  readonly #key: string;

  constructor(store: SessionStore, project: string) {
    this.#store = store;
    this.#key = oauthKey(project);
  }

  async keep(kept: KeptVerifier): Promise<void> {
    await this.#store.setItem(this.#key, JSON.stringify(kept));
  }

  /** The kept verifier, or `null`. */
  async read(): Promise<KeptVerifier | null> {
    let text: string | null;
    try {
      text = await this.#store.getItem(this.#key);
    } catch {
      text = null;
    }

    if (text === null) {
      return null;
    }

    try {
      const parsed: unknown = JSON.parse(text);
      if (
        typeof parsed === "object" &&
        parsed !== null &&
        typeof (parsed as KeptVerifier).provider === "string" &&
        typeof (parsed as KeptVerifier).verifier === "string"
      ) {
        return parsed as KeptVerifier;
      }
    } catch {
      // A broken value is no verifier.
    }

    return null;
  }

  /** Removes `kept`, unless a newer start replaced it. */
  async forget(kept: KeptVerifier): Promise<void> {
    if ((await this.read())?.verifier !== kept.verifier) {
      return;
    }
    try {
      await this.#store.removeItem(this.#key);
    } catch {
      // Nothing to forget.
    }
  }
}

/** Builds `startOAuth` for one client. */
export function oauthStarter(
  auth: AuthService,
  verifiers: OAuthVerifiers,
): (options: StartOAuthOptions) => Promise<OAuthStartResult> {
  return async (options) => {
    if (typeof options.provider !== "string" || options.provider === "") {
      throw new TypeError('startOAuth needs a provider, "google" or "apple".');
    }

    const verifier = base64Url(randomBytes(32));
    const challenge = base64Url(
      new Uint8Array(
        await subtle().digest("SHA-256", new TextEncoder().encode(verifier)),
      ),
    );
    await verifiers.keep({ provider: options.provider, verifier });
    const started = await auth.startOauth(options.provider, {
      redirect_url: String(options.redirectUrl),
      code_challenge: challenge,
      code_challenge_method: "S256",
      ...(options.createUser === undefined
        ? {}
        : { create_user: options.createUser }),
    });
    if (started.authorization_url === null) {
      throw new TypeError(
        "startOAuth got no address; it cannot run as a dry run.",
      );
    }

    const result: OAuthStartResult = {
      authorizationUrl: started.authorization_url,
      expiresAt: started.expires_at,
    };
    const location = (
      browserGlobals() as { location?: { assign?: (url: string) => void } }
    ).location;
    if (options.navigate !== false && typeof location?.assign === "function") {
      location.assign(result.authorizationUrl);
    }

    return result;
  };
}

function subtle(): SubtleCrypto {
  const crypto = (globalThis as { crypto?: { subtle?: SubtleCrypto } }).crypto;
  if (crypto?.subtle === undefined) {
    throw new TypeError(
      "startOAuth needs Web Crypto (crypto.subtle), which every supported runtime has on https or localhost.",
    );
  }

  return crypto.subtle;
}

function randomBytes(count: number): Uint8Array {
  const bytes = new Uint8Array(count);
  globalThis.crypto.getRandomValues(bytes);
  return bytes;
}

function base64Url(bytes: Uint8Array): string {
  let text = "";
  for (const byte of bytes) {
    text += String.fromCharCode(byte);
  }

  return btoa(text).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}
