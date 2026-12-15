import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback } from "react";

import type { Session, SetupStatus } from "@orvano/management";

import { isSignedOut, setCsrfToken } from "@/lib/api/client";
import { management } from "@/lib/api/transport";
import { clearRecents } from "@/palette/recents";
import { basePath } from "@/router/navigation";

export const sessionKey = ["session"] as const;
export const setupKey = ["setup"] as const;
/** Whether this is a local dev instance (`orvano dev`, spec 0059): its own key, read once per page load. */
export const localDevKey = ["local-dev"] as const;

/** The two pages a signed out person may see. They live in the `(entry)` route group. */
export const setupRoute = "/setup/";
export const signInRoute = "/sign-in/";
/** The invite page: reachable signed in and signed out, and never redirected away by the gate (spec 0011). */
export const inviteRoute = "/invite/";
/** The two password reset pages (spec 0024): reachable signed in and signed out, never redirected by the gate. */
export const forgotPasswordRoute = "/forgot-password/";
export const resetPasswordRoute = "/reset-password/";
/** The topic email unsubscribe page (spec 0054, AC-20): for anyone holding a link, signed in or not, never redirected. */
export const unsubscribeRoute = "/unsubscribe/";
export const projectsRoute = "/";
/** The setup check (spec 0091, AC-20): where a claim made in this tab lands. */
export const setupCheckRoute = "/setup-check/";

let claimedInThisTab = false;

/** The setup form's successful claim: from now on this tab leaves `/setup/` for the setup check. */
export function markClaimed() {
  claimedInThisTab = true;
}

/** Where a signed in visit to `/setup/` goes: the setup check right after a claim here, else Projects. */
export function afterSetupRoute(): string {
  return claimedInThisTab ? setupCheckRoute : projectsRoute;
}
/**
 * The CLI sign in approval page (spec 0031): it needs a session like any console page, but any session may approve,
 * whatever its access, so the gate never swaps it for "finishing setup" or "no access".
 */
export const deviceRoute = "/device/";
/**
 * The agent sign in consent page (spec 0063, AC-22): like the CLI approval page it needs a session but is shown
 * whatever its access (a viewer or an account with no membership may only deny). With an `#error=` fragment it shows
 * only that error, so the gate lets it through signed out.
 */
export const authorizeRoute = "/authorize/";

export { basePath };

/**
 * Where to go after sign in (spec 0010, "next"): a path under `/console/` only, never `//host` or one with a
 * backslash; anything else goes to the Projects page. Answers a path inside the console, without `/console`.
 */
export function safeNext(next: string | null | undefined): string {
  if (
    !next ||
    !next.startsWith(`${basePath}/`) ||
    next.startsWith("//") ||
    next.includes("\\")
  ) {
    return projectsRoute;
  }
  const inside = next.slice(basePath.length);
  return inside.startsWith("//") ? projectsRoute : inside;
}

/** Drops the trailing slash, so `/setup/` and `/setup` compare equal. */
export function normalisePath(pathname: string): string {
  return pathname.length > 1 ? pathname.replace(/\/+$/, "") : pathname;
}

/**
 * The pages the gate lets through signed in or not: the invite page, the two password reset pages and the
 * unsubscribe page.
 */
export function isOpenPath(pathname: string): boolean {
  const path = normalisePath(pathname);
  if (isAuthorizePath(pathname) && authorizeError() !== null) {
    return true;
  }
  return [
    inviteRoute,
    forgotPasswordRoute,
    resetPasswordRoute,
    unsubscribeRoute,
  ].some((route) => path === normalisePath(route));
}

export function isDevicePath(pathname: string): boolean {
  const path = normalisePath(pathname);
  return path === normalisePath(deviceRoute) || isAuthorizePath(pathname);
}

export function isAuthorizePath(pathname: string): boolean {
  return normalisePath(pathname) === normalisePath(authorizeRoute);
}

/** The error code in the consent page's `#error=` fragment, or `null`. */
export function authorizeError(): string | null {
  if (typeof window === "undefined") {
    return null;
  }
  return new URLSearchParams(window.location.hash.slice(1)).get("error");
}

export function isEntryPath(pathname: string): boolean {
  const path = normalisePath(pathname);
  return (
    path === normalisePath(setupRoute) || path === normalisePath(signInRoute)
  );
}

async function readSession(): Promise<Session> {
  const session = await management.account.getSession();
  setCsrfToken(session.csrf_token);
  return session;
}

/** The signed in session: `GET /v1/account/session`, cached under `["session"]`. Never retried by itself. */
export function useSessionQuery() {
  return useQuery({
    queryKey: sessionKey,
    queryFn: readSession,
    retry: false,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  });
}

/** `GET /v1/setup`, asked only once the session read answered `401`. */
export function useSetupQuery(enabled: boolean) {
  return useQuery({
    queryKey: setupKey,
    queryFn: () => management.setup.getStatus(),
    enabled,
    retry: false,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  });
}

/**
 * Whether the instance says it is a local dev instance (`local_dev` on `GET /v1/setup`, spec 0059, AC-10). Read once
 * whether signed in or not, never retried; until it answers, or if it fails, the answer is no.
 */
export function useLocalDev(): boolean {
  const query = useQuery({
    queryKey: localDevKey,
    queryFn: async () => (await management.setup.getStatus()).local_dev,
    retry: false,
    staleTime: Infinity,
    gcTime: Infinity,
    refetchOnWindowFocus: false,
  });
  return query.data === true;
}

/** The session as the account menu and pages read it, once the gate has let them render. */
export function useSession(): Session | undefined {
  return useSessionQuery().data;
}

/**
 * Starts a session from the body the claim or sign in answered: caches it and its CSRF token, so the gate lets the
 * console render without reading it again.
 */
export function useStartSession() {
  const client = useQueryClient();
  return useCallback(
    (session: Session) => {
      setCsrfToken(session.csrf_token);
      client.setQueryData(sessionKey, session);
      client.setQueryData(setupKey, {
        claimed: true,
        local_dev: client.getQueryData<boolean>(localDevKey) === true,
      } satisfies SetupStatus);
    },
    [client],
  );
}

/** Forgets the session: the gate then leads to sign in. */
export function useEndSession() {
  const client = useQueryClient();
  return useCallback(() => {
    setCsrfToken(null);
    // Reset, not remove: the gate's active query reads the session again, gets 401 and leads to sign in.
    void client.resetQueries({ queryKey: sessionKey });
  }, [client]);
}

/**
 * `DELETE /v1/account/session`, or `/sessions` for every device. A `401` counts as signed out already (spec 0010,
 * AC-13); any other problem is thrown. Once signed out, the command palette's recents of `account` are removed
 * (spec 0088, AC-15).
 */
export async function signOut(
  everywhere: boolean,
  account?: string,
): Promise<void> {
  try {
    await (everywhere
      ? management.account.deleteSessions()
      : management.account.deleteSession());
  } catch (error) {
    if (!isSignedOut(error)) {
      throw error;
    }
  }
  if (account) {
    clearRecents(account);
  }
}
