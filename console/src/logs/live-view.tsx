"use client";

import { ArrowDown, Eraser, Pause, Play } from "lucide-react";
import { useLayoutEffect, useState, type RefObject } from "react";

import { Button } from "@/components/ui/button";

import { EntryRow, type EntryContext } from "./entry";
import type { LogFilters } from "./filters";
import {
  maxEntries,
  useLogFollow,
  type FollowFilters,
  type FollowState,
} from "./follow";
import { ProblemHint, searchProblem } from "./problems";

const stateText: Record<FollowState, string> = {
  following: "Following",
  paused: "Paused",
  waiting: "Waiting",
  stopped: "Stopped",
};

/** What Live follows: the service, level, function and search, never the time, order or request ID (AC-6). */
export function followFilters(filters: LogFilters): FollowFilters {
  const follow: FollowFilters = {};
  if (filters.function) follow.function = filters.function;
  if (filters.service) follow.service = filters.service;
  if (filters.level) follow.level = filters.level;
  if (filters.q) follow.q = filters.q;
  return follow;
}

/**
 * Live mode (spec 0071, AC-6): the shared follower of the function Logs tab over the page's filters. Mount it once per
 * filter set (a `key`), so a filter change starts with an empty view and seen set.
 */
export function LiveView({
  project,
  filters,
  context,
  listRef,
}: {
  project: string;
  filters: LogFilters;
  context: EntryContext;
  listRef: RefObject<HTMLElement | null>;
}) {
  const follow = useLogFollow(project, followFilters(filters));
  const { view } = follow;
  const [atEnd, setAtEnd] = useState(true);
  const paused = view.state === "paused";
  const filtered =
    filters.function || filters.service || filters.level || filters.q;

  useLayoutEffect(() => {
    const el = listRef.current;
    if (el && atEnd) {
      el.scrollTop = el.scrollHeight;
    }
  }, [view.entries, atEnd, listRef]);

  const problem = view.state === "stopped" ? searchProblem(view.error) : null;

  return (
    <section aria-label="Live log" className="flex flex-col gap-2">
      <div className="flex flex-wrap items-center gap-2">
        {paused ? (
          <Button variant="secondary" size="sm" onClick={follow.resume}>
            <Play aria-hidden="true" data-icon="inline-start" />
            Resume
          </Button>
        ) : (
          <Button
            variant="secondary"
            size="sm"
            disabled={view.state === "stopped"}
            onClick={follow.pause}
          >
            <Pause aria-hidden="true" data-icon="inline-start" />
            Pause
          </Button>
        )}
        <Button variant="ghost" size="sm" onClick={follow.clear}>
          <Eraser aria-hidden="true" data-icon="inline-start" />
          Clear
        </Button>
        {!atEnd && (
          <Button
            variant="ghost"
            size="sm"
            onClick={() => {
              setAtEnd(true);
              listRef.current?.focus();
            }}
          >
            <ArrowDown aria-hidden="true" data-icon="inline-start" />
            Jump to end
          </Button>
        )}
        <p role="status" className="ml-auto text-small text-ink">
          {stateText[view.state]}
        </p>
      </div>
      {view.gap && (
        <p className="text-small text-ink-muted">
          The log was paused for over an hour: entries older than the
          server&apos;s last hour were not fetched.
        </p>
      )}
      {view.overflow && (
        <p className="text-small text-ink-muted">
          More entries arrived than the view can follow; the newest are shown.
        </p>
      )}
      {view.dropped > 0 && (
        <p className="text-small text-ink-muted">
          {view.dropped.toLocaleString()} older entries were removed from view;
          it keeps the newest {maxEntries.toLocaleString()}.
        </p>
      )}
      {problem && (
        <ProblemHint problem={problem} since={0} onRetry={follow.retry} />
      )}
      <ol
        ref={listRef as RefObject<HTMLOListElement | null>}
        tabIndex={0}
        aria-label="Project log"
        onScroll={(event) => {
          const el = event.currentTarget;
          setAtEnd(el.scrollHeight - el.scrollTop - el.clientHeight < 24);
        }}
        className="flex h-[32rem] flex-col divide-y divide-border overflow-auto rounded-md border border-border font-mono text-mono-small outline-none focus-visible:ring-2 focus-visible:ring-ring"
      >
        {view.entries.length === 0 ? (
          <li className="p-3 text-ink-muted">
            {filtered
              ? "No entry of the last hour matches these filters yet."
              : "No log entry in the last hour yet. New ones show here as they arrive."}
          </li>
        ) : (
          view.entries.map((entry) => (
            <EntryRow key={entry.id} entry={entry} context={context} />
          ))
        )}
      </ol>
    </section>
  );
}
