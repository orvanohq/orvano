import { useQueryClient } from "@tanstack/react-query";
import { usePathname, useRouter, useSearch } from "@/router/navigation";
import {
  useCallback,
  useEffect,
  useRef,
  useState,
  type ReactNode,
} from "react";
import { OrvanoApiError } from "orvano";

import { Button } from "@/components/ui/button";
import {
  isSignedOut,
  setAccessChangedHandler,
  setSignedOutHandler,
  waitInWords,
} from "@/lib/api/client";

import { EntryCard, EntryFrame } from "./entry-frame";
import {
  basePath,
  isDevicePath,
  isEntryPath,
  isOpenPath,
  normalisePath,
  afterSetupRoute,
  safeNext,
  sessionKey,
  signOut,
  setupRoute,
  signInRoute,
  useEndSession,
  useSessionQuery,
  useSetupQuery,
} from "./session";

/** Waits before each automatic retry of an unreachable Orvano: 2, 4, 8, 16, then every 30 seconds. */
const retryDelays = [2, 4, 8, 16];
const retryEvery = 30;

/** How long "finishing setup" polls for the organization before it gives up. */
const setupPollSeconds = 30;

/**
 * Every console page sits behind this (spec 0010, "Session gate"). It reads the session; signed out it asks the setup
 * status and leads to `/console/setup/` (unclaimed) or `/console/sign-in/?next=…` (claimed). Signed in on an entry
 * page it leads to the Projects page; signed in while waiting to become a member (`access: "pending"`) it shows
 * "finishing setup", and signed in with no access left (`access: "none"`, spec 0011) it says so with a way to sign out.
 * The invite page, the two password reset pages and the unsubscribe page are let through signed in or not. The CLI approval page
 * (`/console/device/`, spec 0031) needs a session but is shown whatever its access. When Orvano cannot answer it shows one "can't reach Orvano" state
 * that retries by itself. The console is a static export, so
 * all of this runs in the browser.
 */
export function SessionGate({ children }: { children: ReactNode }) {
  const pathname = usePathname();
  // The router's own query string, never `window.location`: the router writes the address before it renders, so a
  // render between the two would read the next page's query with this page's path (spec 0074).
  const search = useSearch();
  const router = useRouter();
  const client = useQueryClient();
  const entry = isEntryPath(pathname);
  const open = isOpenPath(pathname);
  const session = useSessionQuery();
  const signedOut = isSignedOut(session.error);
  const setup = useSetupQuery(signedOut);

  // Any 401 elsewhere (a session that ended on another device) reads the session again, which leads to sign in.
  // Reset, not invalidate: an invalidated query keeps the old session when the read answers 401, so the gate would
  // stay signed in and every page that mounts would read the session again, until the rate limit refuses it.
  useEffect(() => {
    setSignedOutHandler(() => {
      if (client.getQueryState(sessionKey)?.status === "success") {
        void client.resetQueries({ queryKey: sessionKey });
      }
    });
    // A role change or removal shows as a 403: read the session again, so the rail and controls follow.
    setAccessChangedHandler(() => {
      if (client.getQueryState(sessionKey)?.status === "success") {
        void client.invalidateQueries({ queryKey: sessionKey });
      }
    });
    return () => {
      setSignedOutHandler(null);
      setAccessChangedHandler(null);
    };
  }, [client]);

  const target = where(
    pathname,
    search,
    session.data !== undefined,
    signedOut ? setup.data?.claimed : undefined,
  );
  useEffect(() => {
    if (target) {
      router.replace(target);
    }
  }, [router, target]);

  const failure = signedOut
    ? setup.error
    : session.error && !signedOut
      ? session.error
      : null;
  const retry = useCallback(async () => {
    if (session.error && !signedOut) {
      await session.refetch();
    } else {
      await setup.refetch();
    }
  }, [session, setup, signedOut]);

  if (failure) {
    return <Unreachable error={failure} onRetry={retry} />;
  }

  const known =
    session.data !== undefined || (signedOut && setup.data !== undefined);
  if (!known || target) {
    return <GateLoading />;
  }

  if (session.data && !entry && !open && !isDevicePath(pathname)) {
    if (session.data.access === "pending") {
      return <FinishingSetup onPoll={() => session.refetch()} />;
    }
    if (session.data.access === "none") {
      return (
        <NoAccess
          email={session.data.account.email}
          account={session.data.account.id}
        />
      );
    }
  }

  return children;
}

/**
 * Where the gate sends a page, or `null` to stay. `claimed` is the setup status, known only when signed out.
 */
function where(
  pathname: string,
  search: string,
  signedIn: boolean,
  claimed: boolean | undefined,
): string | null {
  if (isOpenPath(pathname)) {
    return null;
  }

  const path = normalisePath(pathname);
  const onSetup = path === normalisePath(setupRoute);
  const onSignIn = path === normalisePath(signInRoute);

  if (signedIn) {
    if (onSetup) {
      return afterSetupRoute();
    }
    if (onSignIn) {
      return safeNext(new URLSearchParams(search).get("next"));
    }
    return null;
  }

  if (claimed === undefined) {
    return null;
  }

  if (!claimed) {
    return onSetup ? null : setupRoute;
  }

  if (onSignIn) {
    return null;
  }

  return onSetup
    ? signInRoute
    : `${signInRoute}?next=${encodeURIComponent(`${basePath}${pathname}${search}`)}`;
}

/** A quiet full page placeholder while the session is read. */
function GateLoading() {
  return (
    <div
      aria-busy="true"
      aria-live="polite"
      className="flex min-h-svh flex-col bg-surface"
    >
      <span className="sr-only">Loading the console</span>
      <div
        aria-hidden="true"
        className="h-12 shrink-0 border-b border-border"
      />
      <div aria-hidden="true" className="flex flex-1">
        <div className="hidden w-14 shrink-0 border-r border-border bg-surface-subtle md:block" />
        <div className="flex flex-1 flex-col gap-4 p-6">
          <div className="h-7 w-48 animate-pulse rounded-md bg-surface-subtle" />
          <div className="h-4 w-80 max-w-full animate-pulse rounded-md bg-surface-subtle" />
          <div className="h-40 w-full max-w-3xl animate-pulse rounded-lg bg-surface-subtle" />
        </div>
      </div>
    </div>
  );
}

/**
 * Orvano gave no answer, or answered `503` or `429`: one state for all of them, retrying by itself after 2, 4, 8, 16
 * and then every 30 seconds (or after `Retry-After`), with a button to retry now.
 */
function Unreachable({
  error,
  onRetry,
}: {
  error: unknown;
  onRetry: () => Promise<void>;
}) {
  const [attempt, setAttempt] = useState(0);
  const [retrying, setRetrying] = useState(false);
  const retryAfter = error instanceof OrvanoApiError ? error.retryAfter : null;
  const wait = retryAfter ?? retryDelays[attempt] ?? retryEvery;
  const running = useRef(false);
  const latest = useRef(onRetry);
  useEffect(() => {
    latest.current = onRetry;
  }, [onRetry]);

  const run = useCallback(async () => {
    if (running.current) {
      return;
    }
    running.current = true;
    setRetrying(true);
    try {
      await latest.current();
    } finally {
      running.current = false;
      setRetrying(false);
      setAttempt((n) => n + 1);
    }
  }, []);

  const detail =
    error instanceof OrvanoApiError && error.status === 429
      ? "Orvano is receiving too many requests right now."
      : error instanceof OrvanoApiError && error.status === 503
        ? "Orvano is starting or cannot reach its database right now."
        : error instanceof OrvanoApiError
          ? error.detail
          : "The console could not reach the Orvano server. Check that it is running and that this address is right.";

  return (
    <EntryFrame>
      <EntryCard
        title="Can't reach Orvano"
        description={detail}
        headingId="gate-unreachable"
      >
        <p role="status" className="text-small text-ink-muted">
          {retrying ? (
            "Trying again…"
          ) : (
            <Countdown key={attempt} seconds={wait} onDone={run} />
          )}
        </p>
        <Button
          onClick={() => void run()}
          disabled={retrying}
          className="w-full"
        >
          Retry now
        </Button>
      </EntryCard>
    </EntryFrame>
  );
}

/**
 * Signed in right after the claim, before the Projects module has made the organization: polls the session every
 * second for up to 30 seconds, then says how to repair it (spec 0010, AC-16).
 */
function FinishingSetup({ onPoll }: { onPoll: () => Promise<unknown> }) {
  const [gaveUp, setGaveUp] = useState(false);
  const latest = useRef(onPoll);
  useEffect(() => {
    latest.current = onPoll;
  }, [onPoll]);

  useEffect(() => {
    const started = Date.now();
    const poll = window.setInterval(() => {
      if (Date.now() - started >= setupPollSeconds * 1000) {
        window.clearInterval(poll);
        setGaveUp(true);
        return;
      }
      void latest.current();
    }, 1000);
    return () => window.clearInterval(poll);
  }, []);

  if (gaveUp) {
    return (
      <EntryFrame>
        <EntryCard
          title="Setup did not finish"
          headingId="gate-setup-failed"
          description="Your account exists, but Orvano has not made your organization yet."
        >
          <div
            role="alert"
            className="flex flex-col gap-2 rounded-md border border-danger bg-danger-subtle p-4 text-body text-ink"
          >
            <p>
              Restart <code className="font-mono text-mono-small">orvano</code>:
              it finishes the setup when it starts. If this page stays, read the
              logs with{" "}
              <code className="font-mono text-mono-small">
                docker compose logs orvano
              </code>
              .
            </p>
          </div>
          <Button onClick={() => window.location.reload()} className="w-full">
            Check again
          </Button>
        </EntryCard>
      </EntryFrame>
    );
  }

  return (
    <EntryFrame>
      <EntryCard
        title="Finishing setup"
        headingId="gate-finishing"
        description="Orvano is making your organization. This takes a moment."
      >
        <div
          role="status"
          aria-live="polite"
          className="flex items-center gap-3 text-body text-ink-muted"
        >
          <span
            aria-hidden="true"
            className="size-4 animate-spin rounded-full border-2 border-border border-t-brand"
          />
          Setting up your organization…
        </div>
      </EntryCard>
    </EntryFrame>
  );
}

/**
 * Signed in, but removed from the organization (spec 0011, AC-16): the account is about to be deleted. Says so, and
 * offers sign out; an admin can invite the email again.
 */
function NoAccess({ email, account }: { email: string; account: string }) {
  const endSession = useEndSession();
  const [busy, setBusy] = useState(false);
  const leave = async () => {
    setBusy(true);
    try {
      await signOut(false, account);
    } finally {
      endSession();
    }
  };

  return (
    <EntryFrame>
      <EntryCard
        title="You no longer have access to this instance"
        headingId="gate-no-access"
        description={
          <>
            You are signed in as <span className="text-ink">{email}</span>, but
            an admin removed you from this organization.
          </>
        }
      >
        <p className="text-body text-ink-muted">
          To come back, ask an admin to invite you again.
        </p>
        <Button onClick={() => void leave()} disabled={busy} className="w-full">
          Sign out
        </Button>
      </EntryCard>
    </EntryFrame>
  );
}

/** "Trying again in N seconds.", counting down once, then calling `onDone`. Keyed by the attempt, so it restarts. */
function Countdown({
  seconds,
  onDone,
}: {
  seconds: number;
  onDone: () => void;
}) {
  const [left, setLeft] = useState(seconds);

  useEffect(() => {
    const started = Date.now();
    const tick = window.setInterval(() => {
      const remaining = Math.max(
        0,
        seconds - Math.floor((Date.now() - started) / 1000),
      );
      setLeft(remaining);
      if (remaining === 0) {
        window.clearInterval(tick);
        onDone();
      }
    }, 1000);
    return () => window.clearInterval(tick);
  }, [seconds, onDone]);

  return <>{`Trying again in ${waitInWords(left)}.`}</>;
}
