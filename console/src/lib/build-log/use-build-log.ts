import { useEffect, useRef, useState } from "react";
import { OrvanoApiError } from "orvano";

import type {
  FunctionBuildLogLine,
  FunctionBuildLogPage,
} from "@orvano/management";

import { sleep } from "@/lib/sleep";

/** The most lines a log sheet keeps; the oldest go first (spec 0068, AC-6; spec 0090, AC-7). */
export const maxLogLines = 10_000;

/** How many failed reads in a row the follow takes before it stops. */
const maxRetries = 5;

/** Lines read at once. */
const pageSize = 500;

/** One read of a build log: the lines after `after`, waiting up to `wait` seconds for new ones. */
export type BuildLogRead = (
  read: { after: number; limit: number; wait: number },
  signal: AbortSignal,
) => Promise<FunctionBuildLogPage>;

export type BuildLogState = {
  lines: FunctionBuildLogLine[];
  /** Lines dropped from the top past `maxLogLines`. */
  dropped: number;
  done: boolean;
  truncated: boolean;
  error: unknown;
  notFound: boolean;
};

const startState: BuildLogState = {
  lines: [],
  dropped: 0,
  done: false,
  truncated: false,
  error: null,
  notFound: false,
};

/** The codes every build log read answers for a log that is not there: a bad or unknown ID. */
const missingIds = new Set(["id.invalid", "id.wrong_type"]);

/**
 * Follows a build log (spec 0068, AC-6, shared by spec 0090, AC-7): from `after` 0, 500 lines a read, `wait` 0 while
 * a page comes back full and 20 once caught up, until `done`. A failed read waits its `Retry-After` (else 2 seconds)
 * and tries again, at most 5 times in a row. `source` names the log being read (`null` when the sheet is closed): a
 * new source starts over and aborts the read in flight. `read` makes one call; `notFoundCodes` are the problem codes
 * that mean the log's build, deployment or owner is gone. `retry` starts again after a stop.
 */
export function useBuildLog(
  source: string | null,
  read: BuildLogRead,
  notFoundCodes: readonly string[],
) {
  const [state, setState] = useState<BuildLogState>(startState);
  const [attempt, setAttempt] = useState(0);
  const reader = useRef(read);
  const missing = useRef(notFoundCodes);
  useEffect(() => {
    reader.current = read;
    missing.current = notFoundCodes;
  });

  useEffect(() => {
    if (source === null) {
      return;
    }
    const controller = new AbortController();
    const { signal } = controller;
    setState(startState);

    void (async () => {
      let after = 0;
      let failures = 0;
      let full = true;
      while (!signal.aborted) {
        try {
          const page = await reader.current(
            { after, limit: pageSize, wait: full ? 0 : 20 },
            signal,
          );
          if (signal.aborted) {
            return;
          }
          failures = 0;
          full = page.lines.length >= pageSize;
          after = page.next_after;
          setState((prev) => {
            const all = [...prev.lines, ...page.lines];
            const over = Math.max(0, all.length - maxLogLines);
            return {
              ...prev,
              lines: over > 0 ? all.slice(over) : all,
              dropped: prev.dropped + over,
              done: page.done,
              truncated: page.truncated,
              error: null,
            };
          });
          if (page.done) {
            return;
          }
        } catch (error) {
          if (signal.aborted) {
            return;
          }
          if (
            error instanceof OrvanoApiError &&
            (missingIds.has(error.code) || missing.current.includes(error.code))
          ) {
            setState((prev) => ({ ...prev, notFound: true }));
            return;
          }
          failures += 1;
          if (failures > maxRetries) {
            setState((prev) => ({ ...prev, error }));
            return;
          }
          const wait =
            error instanceof OrvanoApiError && error.retryAfter
              ? error.retryAfter * 1_000
              : 2_000;
          await sleep(wait, signal);
        }
      }
    })();

    return () => controller.abort();
  }, [source, attempt]);

  return { ...state, retry: () => setAttempt((n) => n + 1) };
}

export type BuildLog = ReturnType<typeof useBuildLog>;
