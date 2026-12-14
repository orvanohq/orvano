"use client";

import {
  useEffect,
  useId,
  useRef,
  type ReactNode,
  type RefObject,
} from "react";
import { OrvanoApiError } from "orvano";

import type { RequestExplanation } from "@orvano/management";

import { Button } from "@/components/ui/button";
import { SafeText } from "@/functions/text";

import { ProblemHint, searchProblem } from "./problems";

/** A link target only when it is a web address (AC-7); anything else stays text. */
export function webUrl(value: string): string | null {
  try {
    const url = new URL(value);
    return url.protocol === "https:" || url.protocol === "http:"
      ? url.href
      : null;
  } catch {
    return null;
  }
}

function Row({ term, children }: { term: string; children: ReactNode }) {
  return (
    <>
      <dt className="text-ink-muted">{term}</dt>
      <dd className="min-w-0 break-all text-ink">{children}</dd>
    </>
  );
}

/** The explanation of one request (spec 0071, AC-7), over `log.explain`. */
export function ExplainPanel({
  requestId,
  explanation,
  error,
  errorAt,
  loading,
  onRetry,
  takeFocusRef,
}: {
  requestId: string;
  explanation: RequestExplanation | undefined;
  error: unknown;
  errorAt: number;
  loading: boolean;
  onRetry: () => void;
  /** Set by **Show this request**, whose row this panel replaces: the panel takes focus once, so it never falls to the page body. */
  takeFocusRef: RefObject<boolean>;
}) {
  const headingId = useId();
  const panel = useRef<HTMLElement | null>(null);
  useEffect(() => {
    if (takeFocusRef.current) {
      takeFocusRef.current = false;
      panel.current?.focus();
    }
  }, [takeFocusRef]);
  const notFound =
    error instanceof OrvanoApiError && error.code === "logs.request_not_found";
  return (
    <section
      ref={panel}
      tabIndex={-1}
      aria-labelledby={headingId}
      className="flex flex-col gap-3 rounded-lg border border-border bg-surface p-4 outline-none focus-visible:ring-2 focus-visible:ring-ring"
    >
      <h2 id={headingId} className="text-h3 text-ink">
        Request {requestId}
      </h2>
      {loading && !explanation && (
        <p aria-busy="true" className="text-body text-ink-muted">
          Explaining the request…
        </p>
      )}
      {notFound && (
        <div className="flex flex-col items-start gap-2 text-body text-ink">
          <p className="font-semibold">
            No entry for this request in the kept days yet
          </p>
          <p>
            {error instanceof OrvanoApiError
              ? error.hint
              : "Entries reach the stream about a second late."}
          </p>
          <Button variant="secondary" size="sm" onClick={onRetry}>
            Try again
          </Button>
        </div>
      )}
      {error !== null && error !== undefined && !notFound && (
        <ProblemHint
          key={errorAt}
          problem={searchProblem(error)}
          since={errorAt}
          onRetry={onRetry}
        />
      )}
      {explanation && <Explained explanation={explanation} />}
    </section>
  );
}

function Explained({ explanation }: { explanation: RequestExplanation }) {
  const { request, error } = explanation;
  const docs = error ? webUrl(error.docs_url) : null;
  return (
    <>
      <p className="text-body text-ink">
        <SafeText text={explanation.summary} />
      </p>
      {request ? (
        <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-2 text-sm">
          <Row term="Call">
            <SafeText
              text={[request.method, request.route].filter(Boolean).join(" ")}
            />
          </Row>
          {request.operation && <Row term="Operation">{request.operation}</Row>}
          {request.status !== null && <Row term="Status">{request.status}</Row>}
          {request.duration_ms !== null && (
            <Row term="Duration">{request.duration_ms} ms</Row>
          )}
          {request.error_code && (
            <Row term="Error code">{request.error_code}</Row>
          )}
          {request.actor_type && (
            <Row term="Caller">
              {[request.actor_type, request.actor_id].filter(Boolean).join(" ")}
            </Row>
          )}
        </dl>
      ) : (
        <p className="text-body text-ink-muted">
          Only function output was logged for this request.
        </p>
      )}
      {error && (
        <div className="flex flex-col gap-1 rounded-md border border-border bg-surface-subtle p-3 text-body text-ink">
          <p className="font-semibold">
            {error.title}{" "}
            <span className="font-mono text-mono-small">({error.code})</span>
          </p>
          <p>{error.description}</p>
          <p>{error.hint}</p>
          {docs ? (
            <a
              href={docs}
              rel="noreferrer"
              className="self-start text-brand-ink underline underline-offset-2"
            >
              Read about this error
            </a>
          ) : (
            <p className="text-ink-muted">{error.docs_url}</p>
          )}
        </div>
      )}
      {!error && request?.error_code && (
        <p className="text-body text-ink">
          {request.error_code}: No catalog entry for this code.
        </p>
      )}
    </>
  );
}
