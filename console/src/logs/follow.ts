import { useEffect, useRef, useState, useSyncExternalStore } from "react";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import type { LogEntry, LogListParams, ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";
import { sleep } from "@/lib/sleep";

/** The levels the filter offers; each means that level or above (spec 0068, AC-10). */
export const logLevels = ["debug", "info", "warn", "error"] as const;

/** A level in words. */
export const levelLabels: Record<string, string> = {
  debug: "Debug and above",
  info: "Info and above",
  warn: "Warnings and errors",
  error: "Errors only",
};

/** Reads `?level=`: a known level, or nothing with the dropped value to name in a notice. */
export function readLevel(value: string | null): {
  level: (typeof logLevels)[number] | null;
  dropped: string | null;
} {
  if (!value) {
    return { level: null, dropped: null };
  }
  const known = logLevels.find((l) => l === value);
  return known
    ? { level: known, dropped: null }
    : { level: null, dropped: value };
}

/** The most entries the view holds (AC-10). */
export const maxEntries = 1_000;
/** Entries a read asks for. */
const pageSize = 200;
/** Pages one poll may read (AC-18). */
const maxPages = 3;
/** How far before the newest entry seen a poll keeps reading: a run's lines reach the stream up to 5 minutes late. */
const lateWindow = 6 * 60_000;
/** The server's own search window (spec 0065 AC-6); an entry older than this before the newest is never returned. */
const serverHour = 61 * 60_000;
const hour = 60 * 60_000;

/** Compares two stream IDs (decimal `seq` text) as numbers. */
export function compareId(a: string, b: string): number {
  return a.length - b.length || (a < b ? -1 : a > b ? 1 : 0);
}

/** Orders entries oldest first: by `at`, then by `id` as a number (AC-18). */
export function compareEntries(a: LogEntry, b: LogEntry): number {
  return Date.parse(a.at) - Date.parse(b.at) || compareId(a.id, b.id);
}

/** What the follow loop remembers between polls (AC-18). */
export type FollowBook = {
  /** Every ID shown, cleared or dropped, with its time, so none returns. */
  seen: Map<string, number>;
  /** The newest `at` seen, in milliseconds, or null before the first entry. */
  newest: number | null;
  /** Whether the next poll is the first (one page only). */
  first: boolean;
};

/** A fresh book for a new filter. */
export function newBook(): FollowBook {
  return { seen: new Map(), newest: null, first: true };
}

/** One poll's answer: the entries new to the view and whether it read past what it may follow. */
export type PollResult = {
  fresh: LogEntry[];
  pages: number;
  overflow: boolean;
};

/**
 * One poll (AC-18): `log.list` with no `since` or `until`, so the server's clock sets the window, newest first. It
 * follows `next_cursor` while the page's oldest entry is at or after `mark` minus 6 minutes, at most 3 pages; the
 * first poll reads one page. Entries already seen are skipped; the rest are recorded in the book.
 */
export async function poll(
  book: FollowBook,
  read: (cursor: string | undefined) => Promise<{
    data: LogEntry[];
    next_cursor?: string | null;
  }>,
): Promise<PollResult> {
  const mark = book.newest;
  const entries: LogEntry[] = [];
  let cursor: string | undefined;
  let pages = 0;
  let overflow = false;
  for (;;) {
    const page = await read(cursor);
    pages += 1;
    entries.push(...page.data);
    if (book.first || mark === null) {
      break;
    }
    const oldest = page.data.at(-1);
    if (
      !page.next_cursor ||
      !oldest ||
      Date.parse(oldest.at) < mark - lateWindow
    ) {
      break;
    }
    if (pages >= maxPages) {
      overflow = true;
      break;
    }
    cursor = page.next_cursor;
  }
  book.first = false;
  const fresh: LogEntry[] = [];
  for (const entry of entries) {
    if (book.seen.has(entry.id)) {
      continue;
    }
    const at = Date.parse(entry.at);
    book.seen.set(entry.id, at);
    book.newest = book.newest === null ? at : Math.max(book.newest, at);
    fresh.push(entry);
  }
  // An entry older than the server's hour before the newest can never be returned again, so its ID may go.
  if (book.newest !== null) {
    const floor = book.newest - serverHour;
    for (const [id, at] of book.seen) {
      if (at < floor) {
        book.seen.delete(id);
      }
    }
  }
  return { fresh, pages, overflow };
}

/** The entries shown, with what was dropped by the cap. */
export function place(
  shown: LogEntry[],
  fresh: LogEntry[],
): { entries: LogEntry[]; dropped: number } {
  if (fresh.length === 0) {
    return { entries: shown, dropped: 0 };
  }
  const all = [...shown, ...fresh].sort(compareEntries);
  const over = Math.max(0, all.length - maxEntries);
  return { entries: over > 0 ? all.slice(over) : all, dropped: over };
}

/** The follow state in words for the status line (AC-20). */
export type FollowState = "following" | "paused" | "waiting" | "stopped";

/** What the view shows. */
export type FollowView = {
  entries: LogEntry[];
  state: FollowState;
  error: unknown;
  /** Entries dropped by the 1,000 cap since the view started. */
  dropped: number;
  /** A poll stopped at 3 pages with more inside the window. */
  overflow: boolean;
  /** A pause or a hidden tab lasted over an hour. */
  gap: boolean;
};

const startView: FollowView = {
  entries: [],
  state: "following",
  error: null,
  dropped: 0,
  overflow: false,
  gap: false,
};

function subscribeVisibility(onChange: () => void) {
  document.addEventListener("visibilitychange", onChange);
  return () => document.removeEventListener("visibilitychange", onChange);
}

/** Whether the browser tab is visible. */
function useVisible(): boolean {
  return useSyncExternalStore(
    subscribeVisibility,
    () => document.visibilityState === "visible",
    () => true,
  );
}

/** What a failed read does: wait and try again, or stop (AC-10). */
function onFailure(
  error: unknown,
  failures: number,
): { wait: number; count: boolean } | null {
  if (error instanceof OrvanoApiError && error.status === 429) {
    return { wait: (error.retryAfter ?? 1) * 1_000, count: false };
  }
  if (
    error instanceof OrvanoApiError &&
    error.status === 503 &&
    error.code === "logs.busy"
  ) {
    return { wait: 1_000, count: false };
  }
  if (
    error instanceof OrvanoNetworkError ||
    (error instanceof OrvanoApiError && error.status >= 500)
  ) {
    return failures < 3 ? { wait: 2_000 * 2 ** failures, count: true } : null;
  }
  return null;
}

/** What a follow reads: every `log.list` filter but the time range, the order and the paging (spec 0071, AC-9). */
export type FollowFilters = Pick<
  LogListParams,
  "function" | "service" | "level" | "request_id" | "q"
>;

/**
 * Follows a project's log stream with some filters (spec 0068, AC-10 and AC-18; spec 0071, AC-6 and AC-9): the
 * function Logs tab passes its function, the Logs page every filter it holds. Mount it once per filter (a `key` of the
 * filters), so a filter change starts with an empty view and an empty seen set. Polls every 3 seconds while the tab is
 * visible and not paused (6 after a poll of more than one page); Pause, a hidden tab, Clear and unmount abort the read
 * in flight, and an answer of an earlier run of the loop is dropped by its generation number.
 */
export function useLogFollow(project: string, filters: FollowFilters) {
  const [view, setView] = useState<FollowView>(startView);
  const [paused, setPaused] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const visible = useVisible();
  const book = useRef<FollowBook>(newBook());
  const generation = useRef(0);
  const idleSince = useRef<number | null>(null);
  const filterKey = JSON.stringify(filters);

  useEffect(() => {
    if (paused || !visible) {
      return;
    }
    const mine = ++generation.current;
    const controller = new AbortController();
    const { signal } = controller;
    const current = () => !signal.aborted && generation.current === mine;
    const idle = idleSince.current;
    idleSince.current = null;

    void (async () => {
      setView((v) => ({
        ...v,
        state: "following",
        error: null,
        gap: v.gap || (idle !== null && Date.now() - idle > hour),
      }));
      let failures = 0;
      while (current()) {
        try {
          const result = await poll(book.current, (cursor) =>
            management.log.list(
              {
                ...filters,
                order: "desc",
                limit: pageSize,
                cursor,
              },
              { project: project as ProjectId, signal },
            ),
          );
          if (!current()) {
            return;
          }
          failures = 0;
          setView((v) => {
            const { entries, dropped } = place(v.entries, result.fresh);
            return {
              ...v,
              entries,
              state: "following",
              error: null,
              dropped: v.dropped + dropped,
              overflow: v.overflow || result.overflow,
            };
          });
          await sleep(result.pages > 1 ? 6_000 : 3_000, signal);
        } catch (error) {
          if (!current()) {
            return;
          }
          const next = onFailure(error, failures);
          if (!next) {
            setView((v) => ({ ...v, state: "stopped", error }));
            return;
          }
          if (next.count) {
            failures += 1;
          }
          setView((v) => ({ ...v, state: "waiting" }));
          await sleep(next.wait, signal);
        }
      }
    })();

    return () => {
      controller.abort();
      generation.current += 1;
      idleSince.current = Date.now();
    };
    // The filters are read once per run of the loop; a change of them remounts the hook (its `key`), so only their
    // text is a dependency.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [project, filterKey, paused, visible, attempt]);

  return {
    view: paused ? { ...view, state: "paused" as const } : view,
    pause: () => setPaused(true),
    resume: () => setPaused(false),
    /** Empties the view and keeps following; the cleared IDs stay seen, so they never return. */
    clear: () => {
      setView((v) => ({
        ...v,
        entries: [],
        dropped: 0,
        overflow: false,
        gap: false,
      }));
      setAttempt((n) => n + 1);
    },
    /** Starts following again after a stop, keeping the view. */
    retry: () => {
      setPaused(false);
      setAttempt((n) => n + 1);
    },
  };
}
