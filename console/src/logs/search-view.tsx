"use client";

import { RefreshCw } from "lucide-react";
import { useEffect, useId, useState, type RefObject } from "react";

import { Button } from "@/components/ui/button";

import { EntryRow, type EntryContext } from "./entry";
import { ExplainPanel } from "./explain-panel";
import { rangeLabels, searchParams, type LogFilters } from "./filters";
import {
  isCursorInvalid,
  ProblemHint,
  searchProblem,
  type BarProblem,
} from "./problems";
import {
  maxSearchPages,
  searchPageSize,
  useExplain,
  useLogSearch,
} from "./search";

/** The browser clock in whole seconds: a search's anchor (spec 0071, AC-4). */
function now(): number {
  return Math.floor(Date.now() / 1_000) * 1_000;
}

/** An entry count in words. */
function count(n: number): string {
  return n === 1 ? "1 entry" : `${n.toLocaleString()} entries`;
}

/**
 * Search mode (spec 0071, AC-4, AC-7, AC-8): one search of the page's filters, mounted once per filter set (a `key`),
 * so a filter change starts with a new anchor. **Refresh** takes a new anchor; a cursor the server no longer takes
 * starts the search again once with the same anchor.
 */
export function SearchView({
  project,
  filters,
  context,
  listRef,
  rangeErrorId,
  onBarProblem,
}: {
  project: string;
  filters: LogFilters;
  context: EntryContext;
  listRef: RefObject<HTMLElement | null>;
  rangeErrorId: string;
  /** Reports what the filter bar shows of a failed read (AC-8). */
  onBarProblem: (problem: BarProblem) => void;
}) {
  const [anchor, setAnchor] = useState(now);
  const [run, setRun] = useState(0);
  const [explainRun, setExplainRun] = useState(0);
  const [restarts, setRestarts] = useState(0);
  const headingId = useId();

  const params = searchParams(filters, anchor);
  const search = useLogSearch(project, params, run, true);
  const explain = useExplain(project, filters.request_id, explainRun);

  const pages = search.data?.pages ?? [];
  const entries = pages.flatMap((page) => page.data);
  const full = pages.length >= maxSearchPages;
  const error = search.error;
  const problem = error ? searchProblem(error) : null;

  // A cursor the server no longer takes (a session change, a search past its cursor) starts the search once more.
  useEffect(() => {
    if (isCursorInvalid(error) && restarts === 0) {
      // eslint-disable-next-line react-hooks/set-state-in-effect
      setRestarts(1);
      setRun((n) => n + 1);
    }
  }, [error, restarts]);

  const barText = JSON.stringify({
    fields: problem?.fields ?? {},
    rangeTooWide: problem?.rangeTooWide ?? false,
  });
  useEffect(() => {
    onBarProblem(JSON.parse(barText) as BarProblem);
  }, [barText, onBarProblem]);

  const refresh = () => {
    setRestarts(0);
    if (filters.range !== "custom") {
      setAnchor(now());
    }
    setRun((n) => n + 1);
    setExplainRun((n) => n + 1);
  };

  const rangeText = filters.request_id
    ? "every kept day"
    : filters.range === "custom"
      ? "this range"
      : rangeLabels[filters.range].toLowerCase();

  const status = search.isPending
    ? "Loading entries…"
    : search.isFetchingNextPage
      ? `${count(entries.length)}, loading more…`
      : search.isError && pages.length === 0
        ? "The search failed."
        : search.hasNextPage && !full
          ? `${count(entries.length)}, more to load`
          : count(entries.length);

  return (
    <section aria-labelledby={headingId} className="flex flex-col gap-4">
      <h2 id={headingId} className="sr-only">
        Search results
      </h2>
      {filters.request_id && (
        <ExplainPanel
          requestId={filters.request_id}
          explanation={explain.data}
          error={explain.error}
          errorAt={explain.errorUpdatedAt}
          loading={explain.isFetching}
          onRetry={() => void explain.refetch()}
        />
      )}
      <div className="flex flex-wrap items-center gap-2">
        <Button
          variant="secondary"
          size="sm"
          disabled={search.isFetching && !search.isFetchingNextPage}
          onClick={refresh}
        >
          <RefreshCw aria-hidden="true" data-icon="inline-start" />
          Refresh
        </Button>
        <p role="status" className="ml-auto text-small text-ink">
          {status}
        </p>
      </div>
      {problem && !isCursorInvalid(error) && (
        <ProblemHint
          key={search.errorUpdatedAt}
          id={problem.rangeTooWide ? rangeErrorId : undefined}
          problem={problem}
          since={search.errorUpdatedAt}
          onRetry={() =>
            void (search.isFetchNextPageError
              ? search.fetchNextPage()
              : search.refetch())
          }
        />
      )}
      {problem && isCursorInvalid(error) && restarts > 0 && (
        <ProblemHint
          key={search.errorUpdatedAt}
          problem={problem}
          since={search.errorUpdatedAt}
          onRetry={refresh}
        />
      )}
      {search.isPending ? (
        <p aria-busy="true" className="text-body text-ink-muted">
          Loading entries…
        </p>
      ) : entries.length === 0 && !search.isError ? (
        <p className="rounded-md border border-border p-4 text-body text-ink-muted">
          No entry matches in {rangeText}. Entries reach the stream about a
          second after they happen.
        </p>
      ) : entries.length > 0 ? (
        <ol
          ref={listRef as RefObject<HTMLOListElement | null>}
          tabIndex={-1}
          aria-label="Log entries"
          className="flex flex-col divide-y divide-border rounded-md border border-border font-mono text-mono-small outline-none focus-visible:ring-2 focus-visible:ring-ring"
        >
          {entries.map((entry) => (
            <EntryRow key={entry.id} entry={entry} context={context} />
          ))}
        </ol>
      ) : null}
      {entries.length > 0 &&
        (full && search.hasNextPage ? (
          <p className="text-small text-ink-muted">
            The view keeps {count(maxSearchPages * searchPageSize)}. Narrow the
            range or add a filter to see the rest.
          </p>
        ) : search.hasNextPage ? (
          <Button
            variant="secondary"
            className="self-start"
            disabled={search.isFetchingNextPage}
            onClick={() => void search.fetchNextPage()}
          >
            Load more
          </Button>
        ) : (
          <p className="text-small text-ink-muted">
            No more entries in {rangeText}.
          </p>
        ))}
    </section>
  );
}
