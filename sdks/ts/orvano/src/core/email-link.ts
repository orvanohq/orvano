// The email link helper of a user client (spec 0019, AC-13; spec 0018 adds the link parameters).

import type { AuthService } from "../generated/client/services/auth.ts";
import type { User, UserTokens } from "../generated/client/models.ts";
import { browserGlobals } from "./runtime.ts";

/** What `handleEmailLink` answers for a link it understood. */
export type EmailLinkResult =
  | { readonly action: "verify_email"; readonly user: User }
  | { readonly action: "magic_link"; readonly user: User }
  /** A reset (call `auth.resetPassword({ token, password })` next), or a link this SDK version does not post. */
  | { readonly action: string | null; readonly token: string };

const tokenParam = "orvano_token";
const actionParam = "orvano_action";

/** A client that has magic links (spec 0021) carries this method. */
type MagicLinkAuth = {
  signInWithMagicLink?: (body: { token: string }) => Promise<UserTokens>;
};

/** Builds `handleEmailLink` for one client's `auth` service. */
export function emailLinkHandler(
  auth: AuthService,
): (url?: string | URL) => Promise<EmailLinkResult | null> {
  // One answer per page address, so React's double effects get the same promise rather than a cleaned URL's null.
  const handled = new Map<string, Promise<EmailLinkResult | null>>();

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
    const earlier = handled.get(parsed.href);
    if (earlier !== undefined) {
      return earlier;
    }

    const token = parsed.searchParams.get(tokenParam);
    const action = parsed.searchParams.get(actionParam);
    if (token === null || token === "") {
      return Promise.resolve(null);
    }

    if (ownPage) {
      const clean = new URL(parsed.href);
      clean.searchParams.delete(tokenParam);
      clean.searchParams.delete(actionParam);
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

    const answer = handle(auth, action, token);
    if (ownPage) {
      handled.set(parsed.href, answer);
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

  const magic = (auth as unknown as MagicLinkAuth).signInWithMagicLink;
  if (action === "magic_link" && typeof magic === "function") {
    const tokens = await magic.call(auth, { token });
    return { action, user: tokens.user };
  }

  return { action, token };
}
