import { LoadError } from "@/components/states/load-error";
import { useQuery } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useEffect, useState } from "react";

import type { UnsubscribeLink } from "orvano";
import { OrvanoApiError } from "orvano";

import { EntryCard } from "@/auth/entry-frame";
import { Button } from "@/components/ui/button";
import { problemOf, type ActionProblem } from "@/members/action-alert";
import { emailUnsubscribe } from "@/lib/api/transport";

const headingId = "unsubscribe-heading";

/**
 * Reads the token once from the link's `#token=` fragment (the browser never sends a fragment, so the token stays out
 * of every request line, log and `Referer`). `undefined` until read, `null` when there is none.
 */
function useUnsubscribeToken(): string | null | undefined {
  const [token, setToken] = useState<string | null | undefined>(undefined);
  useEffect(() => {
    const found = new URLSearchParams(window.location.hash.slice(1)).get(
      "token",
    );
    // Read once on mount, from the browser only: the page is prerendered without it.
    // eslint-disable-next-line react-hooks/set-state-in-effect
    setToken(found ? found : null);
  }, []);
  return token;
}

/** Moves focus to the card's heading, so a keyboard or screen reader user lands on the new state. */
function focusHeading() {
  const heading = document.getElementById(headingId);
  if (heading) {
    heading.setAttribute("tabindex", "-1");
    heading.focus();
  }
}

/**
 * The unsubscribe page (spec 0054, AC-20): the project and topic names and an "Unsubscribe" button that confirms the
 * link, then "You're unsubscribed from <topic>." A link that does not verify, or names a topic or user that is gone,
 * says it no longer works. `GET` never unsubscribes, so link scanners cannot.
 */
export function UnsubscribeCard() {
  const token = useUnsubscribeToken();
  const link = useQuery({
    queryKey: ["unsubscribe-link", token],
    queryFn: ({ signal }) =>
      emailUnsubscribe.get({ token: token ?? "" }, { signal }),
    enabled: typeof token === "string",
    retry: false,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  });
  const [done, setDone] = useState<UnsubscribeLink | null>(null);
  const [dead, setDead] = useState(false);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);

  const unsubscribe = async () => {
    if (!token) {
      return;
    }
    setProblem(null);
    setBusy(true);
    try {
      setDone(await emailUnsubscribe.confirm({ token }));
      setTimeout(focusHeading);
    } catch (error) {
      if (error instanceof OrvanoApiError && error.status === 404) {
        setDead(true);
        setTimeout(focusHeading);
      } else {
        setProblem(problemOf(error));
      }
    } finally {
      setBusy(false);
    }
  };

  // Only the server's own `404` says the link is dead; any other failure says nothing about it.
  const gone =
    link.error instanceof OrvanoApiError && link.error.status === 404;
  if (link.isError && !gone) {
    return (
      <EntryCard
        title="Unsubscribe"
        headingId={headingId}
        description="The unsubscribe link could not be read."
      >
        <LoadError error={link.error} retry={() => void link.refetch()} />
      </EntryCard>
    );
  }

  if (token === null || dead || gone) {
    return (
      <EntryCard
        title="This unsubscribe link no longer works."
        headingId={headingId}
        description="You won't get more email from it."
      >
        <p className="text-small text-ink-muted">
          The topic or the account it was for may be gone. If email still
          arrives, unsubscribe in the app that sends it.
        </p>
      </EntryCard>
    );
  }

  if (done) {
    return (
      <EntryCard
        title={`You're unsubscribed from ${done.topic_name}.`}
        headingId={headingId}
        description=""
      >
        <p className="text-body text-ink">
          {done.project_name} won&apos;t send you {done.topic_name} email any
          more. To get it again, subscribe in the app.
        </p>
      </EntryCard>
    );
  }

  if (token === undefined || !link.data) {
    return (
      <EntryCard
        title="Unsubscribe"
        headingId={headingId}
        description="Reading your unsubscribe link…"
      >
        <div
          role="status"
          aria-busy="true"
          className="h-16 w-full animate-pulse rounded-md bg-surface-subtle"
        >
          <span className="sr-only">Loading the unsubscribe link</span>
        </div>
      </EntryCard>
    );
  }

  const info = link.data;
  if (!info.subscribed) {
    return (
      <EntryCard
        title={`You're not subscribed to ${info.topic_name}.`}
        headingId={headingId}
        description=""
      >
        <p className="text-body text-ink">
          {info.project_name} doesn&apos;t send you {info.topic_name} email. To
          get it, subscribe in the app.
        </p>
      </EntryCard>
    );
  }

  return (
    <EntryCard
      title={`Unsubscribe from ${info.topic_name}?`}
      headingId={headingId}
      description={
        <>
          You get <span className="text-ink">{info.topic_name}</span> email from{" "}
          <span className="text-ink">{info.project_name}</span>. Unsubscribe to
          stop it. Other email from {info.project_name}, such as sign in links,
          still reaches you.
        </>
      }
    >
      <div role="alert" aria-live="assertive" className="empty:sr-only">
        {problem && (
          <div className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
            <p className="font-semibold">{problem.title}</p>
            {problem.body && <p>{problem.body}</p>}
          </div>
        )}
      </div>
      <Button
        onClick={() => void unsubscribe()}
        disabled={busy}
        className="w-full"
      >
        {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
        {busy ? "Unsubscribing…" : "Unsubscribe"}
      </Button>
    </EntryCard>
  );
}
