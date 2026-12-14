import { History, RefreshCw } from "lucide-react";
import { Link, useRouter, useSearchParams } from "@/router/navigation";
import { useRef } from "react";

import { EmptyState } from "@/components/states/empty-state";
import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { functionsNav } from "@/shell/nav";

import {
  focusFunctionHeading,
  FunctionPage,
  type FunctionTabProps,
} from "../function-page";
import { loaded } from "../functions";
import { functionHref } from "../routes";
import { SelectFilter } from "../select-filter";
import { durationText, statusText } from "../text";
import { RunSheet } from "./run-sheet";
import {
  callerText,
  outcomeLabels,
  outcomeText,
  readOutcome,
  runOutcomes,
  triggerText,
  useRunsQuery,
} from "./runs";
import { When } from "@/components/when";
import { whenText } from "@/lib/time";

/** The Runs tab (spec 0068, AC-8 and AC-9). Every role reads it. */
export function RunsTab() {
  return <FunctionPage>{(props) => <Runs {...props} />}</FunctionPage>;
}

function Runs({ project, fn }: FunctionTabProps) {
  const params = useSearchParams();
  const router = useRouter();
  const { outcome, dropped } = readOutcome(params.get("outcome"));
  const run = params.get("run");
  const runs = useRunsQuery(project, fn.name, outcome);
  const list = loaded(runs.data?.pages);
  const opener = useRef<HTMLElement | null>(null);

  const address = (next: { outcome?: string | null; run?: string | null }) =>
    functionHref(functionsNav.runs.route, project, fn.name, {
      outcome:
        (next.outcome === undefined ? outcome : next.outcome) ?? undefined,
      run: (next.run === undefined ? run : next.run) ?? undefined,
    });

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-end gap-4">
        <SelectFilter
          label="Outcome"
          value={outcome}
          options={runOutcomes}
          labels={outcomeLabels}
          allLabel="All"
          onChange={(next) =>
            router.replace(address({ outcome: next, run: null }), {
              scroll: false,
            })
          }
        />
        <Button
          variant="secondary"
          disabled={runs.isFetching}
          onClick={() => void runs.refetch()}
        >
          <RefreshCw aria-hidden="true" data-icon="inline-start" />
          Refresh
        </Button>
      </div>
      {dropped && (
        <p
          role="status"
          className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
        >
          The page address asked for an outcome the console does not know (
          {dropped}), so every run is shown.
        </p>
      )}
      {runs.isPending ? (
        <TableSkeleton label="Loading the runs" />
      ) : runs.isError ? (
        <LoadError error={runs.error} retry={() => void runs.refetch()} />
      ) : list.length === 0 ? (
        <EmptyState
          icon={History}
          title={outcome ? "No runs match" : "No runs yet"}
        >
          {outcome
            ? `No run of ${fn.name} in the last 7 days ended "${outcomeText(outcome)}".`
            : `Each call of ${fn.name} shows here with its outcome and logs. Runs are kept 7 days.`}
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Runs">
            <Table>
              <caption className="sr-only">
                Runs of {fn.name}, newest first
              </caption>
              <TableHeader>
                <TableRow>
                  <TableHead>Started</TableHead>
                  <TableHead>Outcome</TableHead>
                  <TableHead>Status</TableHead>
                  <TableHead>Duration</TableHead>
                  <TableHead>Trigger</TableHead>
                  <TableHead>Caller</TableHead>
                  <TableHead>Method</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {list.map((r) => (
                  <TableRow key={r.id}>
                    <TableCell>
                      <Link
                        href={address({ run: r.id })}
                        scroll={false}
                        onClick={(event) => {
                          opener.current = event.currentTarget;
                        }}
                        className="text-brand-ink underline underline-offset-2"
                        aria-label={`Run ${r.id}, started ${whenText(r.started_at)}`}
                      >
                        <When value={r.started_at} />
                      </Link>
                    </TableCell>
                    <TableCell className="text-ink">
                      {outcomeText(r.outcome)}
                    </TableCell>
                    <TableCell className="text-ink">
                      {r.status === null ? "None" : statusText(r.status)}
                    </TableCell>
                    <TableCell className="text-ink">
                      {durationText(r.duration_ms)}
                      {r.cold_start && (
                        <span className="text-ink-muted"> cold start</span>
                      )}
                    </TableCell>
                    <TableCell className="text-ink">
                      {triggerText(r.trigger)}
                    </TableCell>
                    <TableCell className="max-w-56 truncate text-ink">
                      {callerText(r.caller_type, r.caller_id)}
                    </TableCell>
                    <TableCell className="font-mono text-mono-small text-ink">
                      {r.method}
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {runs.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={runs.isFetchingNextPage}
              onClick={() => void runs.fetchNextPage()}
            >
              {runs.isFetchingNextPage ? "Loading more…" : "Load more"}
            </Button>
          )}
        </>
      )}
      <RunSheet
        project={project}
        name={fn.name}
        run={run}
        onClose={() =>
          router.replace(address({ run: null }), { scroll: false })
        }
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (opener.current?.isConnected) {
            opener.current.focus();
          } else {
            focusFunctionHeading();
          }
          opener.current = null;
        }}
      />
    </div>
  );
}
