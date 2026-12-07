"use client";

import { OrvanoApiError, OrvanoNetworkError } from "orvano";

/** A failed action on the Members page, as a title and what to do. */
export type ActionProblem = { title: string; body: string };

/** Turns a failed call into words: the problem's own detail and hint. */
export function problemOf(error: unknown): ActionProblem {
  if (error instanceof OrvanoApiError) {
    return { title: error.detail, body: error.hint };
  }
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  return { title: "Something went wrong", body: "Try again." };
}

/** The page's alert for a failed action, announced at once. Empty when there is none. */
export function ActionAlert({ problem }: { problem: ActionProblem | null }) {
  return (
    <div role="alert" aria-live="assertive" className="empty:sr-only">
      {problem && (
        <div className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
          <p className="font-semibold">{problem.title}</p>
          {problem.body && <p>{problem.body}</p>}
        </div>
      )}
    </div>
  );
}
