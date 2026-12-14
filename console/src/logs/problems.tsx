"use client";

import { useEffect, useState } from "react";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import { Button } from "@/components/ui/button";
import { waitInWords } from "@/lib/api/client";

/** The filter a field problem belongs to (AC-8): the time range holds both `since` and `until`. */
export type ProblemField =
  "time" | "service" | "level" | "function" | "request_id" | "q" | "order";

const fieldOf: Record<string, ProblemField> = {
  since: "time",
  until: "time",
  service: "service",
  level: "level",
  function: "function",
  request_id: "request_id",
  q: "q",
  order: "order",
};

/** What the filter bar shows of a failed search: field messages, and whether the range was too wide (AC-8). */
export type BarProblem = {
  fields: Partial<Record<ProblemField, string>>;
  rangeTooWide: boolean;
};

/** What a failed log read says (spec 0071, AC-8). */
export type SearchProblem = {
  title: string;
  body: string;
  /** Messages for the filters a problem names, shown beside them. */
  fields: Partial<Record<ProblemField, string>>;
  /** Seconds to wait before **Try again** may run, for a `429`. */
  wait: number | null;
  /** `logs.range_too_wide`: the hint also describes the Time filter. */
  rangeTooWide: boolean;
};

/** The problem a failed `log.list` or `log.explain` read answered, in words (AC-8). */
export function searchProblem(error: unknown): SearchProblem {
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
      fields: {},
      wait: null,
      rangeTooWide: false,
    };
  }
  if (!(error instanceof OrvanoApiError)) {
    return {
      title: "Something went wrong",
      body: "Try again. If it keeps failing, check the Orvano logs.",
      fields: {},
      wait: null,
      rangeTooWide: false,
    };
  }
  if (error.status === 429) {
    const wait = error.retryAfter ?? 60;
    return {
      title: "Too many log searches",
      body: `Wait ${waitInWords(wait)}, then try again.`,
      fields: {},
      wait,
      rangeTooWide: false,
    };
  }
  const fields: Partial<Record<ProblemField, string>> = {};
  if (error.code === "request.validation_failed") {
    for (const problem of error.errors) {
      const field = fieldOf[problem.field];
      if (field) {
        fields[field] = fields[field]
          ? `${fields[field]} ${problem.detail}`
          : problem.detail;
      }
    }
  }
  return {
    title: error.detail,
    body: error.hint,
    fields,
    wait: null,
    rangeTooWide: error.code === "logs.range_too_wide",
  };
}

/** Whether the problem is a cursor the server no longer takes (AC-8: the search starts again once). */
export function isCursorInvalid(error: unknown): boolean {
  return (
    error instanceof OrvanoApiError &&
    error.code === "pagination.cursor_invalid"
  );
}

/**
 * A failed read as a hint (AC-8): the problem's words and **Try again**, which a `429` keeps disabled until its wait
 * has passed. `since` is when the failure arrived, in milliseconds; the caller keys the hint by it, so a new failure
 * starts a new wait.
 */
export function ProblemHint({
  id,
  problem,
  since,
  onRetry,
}: {
  id?: string;
  problem: SearchProblem;
  since: number;
  onRetry: () => void;
}) {
  const until = problem.wait === null ? 0 : since + problem.wait * 1_000;
  const [waiting, setWaiting] = useState(() => Date.now() < until);
  useEffect(() => {
    const left = until - Date.now();
    if (left <= 0) {
      return;
    }
    const timer = setTimeout(() => setWaiting(false), left);
    return () => clearTimeout(timer);
  }, [until]);
  return (
    <div
      id={id}
      role="alert"
      className="flex flex-col items-start gap-2 rounded-md border border-danger bg-danger-subtle p-3 text-body text-ink"
    >
      <p className="font-semibold">{problem.title}</p>
      {problem.body && <p>{problem.body}</p>}
      <Button
        variant="secondary"
        size="sm"
        disabled={waiting}
        onClick={onRetry}
      >
        Try again
      </Button>
    </div>
  );
}
