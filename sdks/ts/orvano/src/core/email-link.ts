// The email link helper of a user client (spec 0019, AC-13; spec 0018 adds the link parameters; spec 0022 adds the
// `oauth` action, which Google and Apple sign ins land with).

import type { AuthService } from "../generated/client/services/auth.ts";
import type { User, UserTokens } from "../generated/client/models.ts";
import { OrvanoNetworkError } from "./errors.ts";
import type { OAuthVerifiers } from "./oauth.ts";
import { browserGlobals } from "./runtime.ts";

/** What `handleEmailLink` answers for a link it understood. */
export type EmailLinkResult =
  | { readonly action: "verify_email"; readonly user: User }
  | { readonly action: "magic_link"; readonly user: User }
  /** A Google or Apple sign in that finished: the user is signed in. */
  | { readonly action: "oauth"; readonly user: User }
  /**
   * A Google or Apple sign in that did not finish: an Orvano error code such as `auth.oauth_cancelled`, or
   * `sdk.oauth_verifier_missing` when this browser did not start it.
   */
  | { readonly action: "oauth"; readonly error: string }
  /** A reset (call `auth.resetPassword({ token, password })` next), or a link this SDK version does not post. */
  | { readonly action: string | null; readonly token: string };

const tokenParam = "orvano_token";
const actionParam = "orvano_action";
const errorParam = "orvano_error";

/** The error `handleEmailLink` answers for an `oauth` landing this client kept no verifier for. */
export const oauthVerifierMissing = "sdk.oauth_verifier_missing";

/** A client that has magic links (spec 0021) and OAuth (spec 0022) carries these methods. */
type LinkAuth = {
  signInWithMagicLink?: (body: { token: string }) => Promise<UserTokens>;
  signInWithOauth?: (body: {
    code: string;
    code_verifier: string;
  }) => Promise<UserTokens>;
};

/** Builds `handleEmailLink` for one client's `auth` service. */
export function emailLinkHandler(
  auth: AuthService,
  verifiers?: OAuthVerifiers,
): (url?: string | URL) => Promise<EmailLinkResult | null> {
  // One answer per page address, so React's double effects get the same promise rather than a cleaned URL's null.
  const handled = new Map<string, Promise<EmailLinkResult | null>>();
  // The page's link at work, by the cleaned address the page shows meanwhile. It goes once the link is done, so a
  // later visit to the page finds no link there.
  let running:
    | { readonly href: string; readonly answer: Promise<EmailLinkResult> }
    | undefined;

  return (url?: string | URL) => {
    const g = browserGlobals();
    const pageHref =
      typeof g.location?.href === "string" ? g.location.href : undefined;
    const fromPage = url === undefined;
    const raw = url ?? pageHref;
    if (raw === undefined) {
      return Promise.resolve(null);
    }

    let parsed: URL;
    try {
      parsed = new URL(raw, pageHref);
    } catch {
      return Promise.reject(
        new TypeError("handleEmailLink needs an absolute URL here."),
      );
    }
    const ownPage =
      fromPage ||
      (pageHref !== undefined && parsed.href === new URL(pageHref).href);
    const earlier =
      handled.get(parsed.href) ??
      (fromPage && running?.href === parsed.href ? running.answer : undefined);
    if (earlier !== undefined) {
      return earlier;
    }

    const token = parsed.searchParams.get(tokenParam);
    const action = parsed.searchParams.get(actionParam);
    const error = parsed.searchParams.get(errorParam);
    const oauthError = action === "oauth" && error !== null && error !== "";
    if ((token === null || token === "") && !oauthError) {
      return Promise.resolve(null);
    }

    const clean = new URL(parsed.href);
    if (ownPage) {
      clean.searchParams.delete(tokenParam);
      clean.searchParams.delete(actionParam);
      clean.searchParams.delete(errorParam);
      const history = g.history;
      if (typeof history?.replaceState === "function") {
        // Keeps a router's state; the token leaves the address bar and history before anything is sent.
        (
          history.replaceState as (
            state: unknown,
            unused: string,
            url: string,
          ) => void
        ).call(history, history.state, "", clean.href);
      }
    }

    const answer =
      action === "oauth"
        ? handleOAuth(auth, verifiers, token, error)
        : handle(auth, action, token ?? "");
    if (ownPage) {
      handled.set(parsed.href, answer);
      // A link that failed may be tried again.
      answer.catch(() => {
        if (handled.get(parsed.href) === answer) {
          handled.delete(parsed.href);
        }
      });
      const mine = { href: clean.href, answer };
      running = mine;
      const done = () => {
        setTimeout(() => {
          if (running === mine) {
            running = undefined;
          }
        }, 0);
      };
      answer.then(done, done);
    }

    return answer;
  };
}

async function handle(
  auth: AuthService,
  action: string | null,
  token: string,
): Promise<EmailLinkResult> {
  if (action === "verify_email") {
    const user = await auth.verifyEmail({ token });
    return { action, user };
  }

  const magic = (auth as unknown as LinkAuth).signInWithMagicLink;
  if (action === "magic_link" && typeof magic === "function") {
    const tokens = await magic.call(auth, { token });
    return { action, user: tokens.user };
  }

  return { action, token };
}

async function handleOAuth(
  auth: AuthService,
  verifiers: OAuthVerifiers | undefined,
  token: string | null,
  error: string | null,
): Promise<EmailLinkResult> {
  const kept = (await verifiers?.read()) ?? null;
  const signIn = (auth as unknown as LinkAuth).signInWithOauth;
  const ended = token === null || token === "";
  if (ended || kept === null || typeof signIn !== "function") {
    if (kept !== null) {
      await verifiers?.forget(kept);
    }
    return {
      action: "oauth",
      error: (ended ? error : null) ?? oauthVerifierMissing,
    };
  }

  let tokens: UserTokens;
  try {
    tokens = await signIn.call(auth, {
      code: token,
      code_verifier: kept.verifier,
    });
  } catch (failure) {
    // With no answer the same link can be tried again, so its verifier stays.
    if (!(failure instanceof OrvanoNetworkError)) {
      await verifiers?.forget(kept);
    }
    throw failure;
  }
  await verifiers?.forget(kept);
  return { action: "oauth", user: tokens.user };
}
