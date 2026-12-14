"use client";

import { usePathname, useRouter, useSearchParams } from "next/navigation";
import {
  useCallback,
  useEffect,
  useId,
  useMemo,
  useRef,
  useState,
} from "react";

import type { LogEntry } from "@orvano/management";

import { PageHeader } from "@/components/page-header";
import { Button } from "@/components/ui/button";
import { loaded, useFunctionsQuery } from "@/functions/functions";
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import type { EntryContext } from "./entry";
import { EntrySheet } from "./entry-sheet";
import { FilterBar } from "./filter-bar";
import {
  customRangeProblem,
  defaultFilters,
  filtersQuery,
  readFilters,
  searchParams,
  type LogFilters,
} from "./filters";
import { LiveView, followFilters } from "./live-view";
import type { BarProblem } from "./problems";
import { SearchView } from "./search-view";

const item = serviceNav.logs;

/**
 * `/console/project/logs/` (spec 0071): every log a project produces, searched over a range (Search) or followed as it
 * arrives (Live). Every filter, the order and the mode live in the address. The guard has already loaded the project.
 */
export function LogsPage() {
  const project = useGuardedProjectId();
  const params = useSearchParams();
  const router = useRouter();
  const pathname = usePathname();
  const { filters: read, dropped } = readFilters(params);
  // A request ID names one past request, not a stream: Live is read as Search with it (AC-6).
  const liveDropped = read.live && read.request_id !== null;
  const filters: LogFilters = liveDropped ? { ...read, live: false } : read;
  const rangeProblem = customRangeProblem(filters);
  const modeNoteId = useId();
  const rangeErrorId = useId();

  const go = (next: LogFilters) =>
    router.replace(`${pathname}?${filtersQuery(project, next)}`, {
      scroll: false,
    });
  const change = (changes: Partial<LogFilters> | null) =>
    go(
      changes === null
        ? { ...defaultFilters, live: filters.live }
        : { ...filters, ...changes },
    );

  // The function select and the names in entries come from every page of `function.list` (AC-2).
  const functionsQuery = useFunctionsQuery(project);
  const { hasNextPage, isFetchingNextPage, fetchNextPage } = functionsQuery;
  useEffect(() => {
    if (hasNextPage && !isFetchingNextPage) {
      void fetchNextPage();
    }
  }, [hasNextPage, isFetchingNextPage, fetchNextPage]);
  const functionList = loaded(functionsQuery.data?.pages);
  const names = useMemo(
    () => new Map(functionList.map((fn) => [fn.id as string, fn.name])),
    [functionList],
  );
  const choices = functionsQuery.isSuccess
    ? functionList.map((fn) => ({ id: fn.id as string, name: fn.name }))
    : undefined;

  const [barProblem, setBarProblem] = useState<BarProblem>({
    fields: {},
    rangeTooWide: false,
  });
  const onBarProblem = useCallback(
    (problem: BarProblem) => setBarProblem(problem),
    [],
  );
  // A problem belongs to the search that answered it: none in Live, and a bad custom range runs no search.
  const searching = !filters.live && !rangeProblem;

  // The details sheet, opened from state; focus goes back to its button, or to the list when that row is gone.
  const [detail, setDetail] = useState<LogEntry | null>(null);
  const opener = useRef<HTMLElement | null>(null);
  const listRef = useRef<HTMLElement | null>(null);
  const explainFocusRef = useRef(false);

  const showRequest = (requestId: string) => {
    setDetail(null);
    // The same request keeps its row and focus; another remounts the search under the explain panel.
    explainFocusRef.current = requestId !== filters.request_id;
    change({
      request_id: requestId as LogFilters["request_id"],
      live: false,
    });
  };
  const context: EntryContext = {
    project,
    names,
    showRequest,
    openDetails: (entry, button) => {
      opener.current = button;
      setDetail(entry);
    },
  };

  const searchKey = JSON.stringify(searchParams(filters, 0));
  const followKey = JSON.stringify(followFilters(filters));

  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader title={item.title} description={item.description} />
      {(dropped.length > 0 || liveDropped) && (
        <p
          role="status"
          className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
        >
          {dropped.length > 0 &&
            `The page address had a filter the page cannot use (${dropped.join(", ")}), so it was left out. `}
          {liveDropped &&
            "Live does not follow one request, so the page shows a search for it."}
        </p>
      )}
      <div
        role="group"
        aria-label="Mode"
        className="flex flex-wrap items-center gap-2"
      >
        <Button
          variant={filters.live ? "secondary" : "default"}
          size="sm"
          aria-pressed={!filters.live}
          onClick={() => filters.live && change({ live: false })}
        >
          Search
        </Button>
        <Button
          variant={filters.live ? "default" : "secondary"}
          size="sm"
          aria-pressed={filters.live}
          disabled={filters.request_id !== null}
          aria-describedby={
            filters.request_id !== null ? modeNoteId : undefined
          }
          onClick={() => !filters.live && change({ live: true })}
        >
          Live
        </Button>
        {filters.request_id !== null && (
          <p id={modeNoteId} className="text-small text-ink-muted">
            Clear the request ID to follow the log live.
          </p>
        )}
      </div>
      <FilterBar
        filters={filters}
        errors={
          rangeProblem
            ? { time: rangeProblem }
            : searching
              ? barProblem.fields
              : {}
        }
        rangeErrorId={
          searching && barProblem.rangeTooWide ? rangeErrorId : undefined
        }
        functions={choices}
        onChange={change}
      />
      {filters.live ? (
        <LiveView
          key={followKey}
          project={project}
          filters={filters}
          context={context}
          listRef={listRef}
        />
      ) : rangeProblem ? null : (
        <SearchView
          key={searchKey}
          explainFocusRef={explainFocusRef}
          project={project}
          filters={filters}
          context={context}
          listRef={listRef}
          rangeErrorId={rangeErrorId}
          onBarProblem={onBarProblem}
        />
      )}
      <EntrySheet
        entry={detail}
        project={project}
        names={names}
        onClose={() => setDetail(null)}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          const button = opener.current;
          if (button?.isConnected) {
            button.focus();
          } else {
            listRef.current?.focus();
          }
        }}
      />
    </div>
  );
}
