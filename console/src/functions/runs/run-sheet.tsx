import { Link } from "@/router/navigation";
import { OrvanoApiError } from "orvano";

import type { FunctionRunDetail, FunctionRunLog } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";

import { runHref } from "../routes";
import { durationText, SafeText, statusText } from "../text";
import { formatLogTime } from "@/lib/time";
import { FieldsToggle } from "./fields-toggle";
import { callerText, outcomeText, triggerText, useRun } from "./runs";
import { When } from "@/components/when";

/** Whether a run read failed because the run is not there (or its ID cannot be one). */
function isMissing(error: unknown): boolean {
  return (
    error instanceof OrvanoApiError &&
    (error.status === 404 ||
      error.code === "id.invalid" ||
      error.code === "id.wrong_type")
  );
}

/**
 * The run sheet at `?run=` (spec 0068, AC-9): the run's fields with its parent run as a link, and its logs, each line
 * escaped (AC-16) with its fields behind a toggle.
 */
export function RunSheet({
  project,
  name,
  run,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  name: string;
  run: string | null;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const query = useRun(project, name, run);
  const missing = query.isError && isMissing(query.error);

  return (
    <Sheet open={run !== null} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full overflow-y-auto sm:max-w-3xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle className="font-mono break-all">
            {missing ? "Run not found" : (run ?? "Run")}
          </SheetTitle>
          <SheetDescription>
            {missing
              ? `The function ${name} has no run with this ID. Runs are kept 7 days.`
              : `A run of ${name} and its logs.`}
          </SheetDescription>
        </SheetHeader>
        {!missing && (
          <div className="flex flex-col gap-6 px-4 pb-6">
            {query.isPending ? (
              <TableSkeleton label="Loading the run" />
            ) : query.isError ? (
              <LoadError
                error={query.error}
                retry={() => void query.refetch()}
              />
            ) : (
              <>
                <RunFacts project={project} name={name} run={query.data} />
                <RunLogs run={query.data} />
              </>
            )}
          </div>
        )}
      </SheetContent>
    </Sheet>
  );
}

function Fact({
  label,
  children,
}: {
  label: string;
  children: React.ReactNode;
}) {
  return (
    <>
      <dt className="text-ink-muted">{label}</dt>
      <dd className="min-w-0 break-all text-ink">{children}</dd>
    </>
  );
}

function RunFacts({
  project,
  name,
  run,
}: {
  project: string;
  name: string;
  run: FunctionRunDetail;
}) {
  return (
    <dl className="grid grid-cols-[auto_1fr] items-center gap-x-4 gap-y-1 pt-4 text-small">
      <Fact label="Outcome">{outcomeText(run.outcome)}</Fact>
      <Fact label="Status">
        {run.status === null ? "No status" : statusText(run.status)}
      </Fact>
      <Fact label="Started">
        <When value={run.started_at} />
      </Fact>
      <Fact label="Duration">
        {durationText(run.duration_ms)}
        {run.cold_start && " (cold start)"}
      </Fact>
      <Fact label="Trigger">{triggerText(run.trigger)}</Fact>
      {run.trigger_id && (
        <Fact label="Trigger ID">
          <span className="font-mono text-mono-small">{run.trigger_id}</span>
        </Fact>
      )}
      <Fact label="Caller">{callerText(run.caller_type, run.caller_id)}</Fact>
      <Fact label="Method">
        <span className="font-mono text-mono-small">{run.method}</span>
      </Fact>
      <Fact label="Deployment">
        {run.deployment_id ? (
          <span className="font-mono text-mono-small">{run.deployment_id}</span>
        ) : (
          "None"
        )}
      </Fact>
      {run.parent_run_id && (
        <Fact label="Parent run">
          <Link
            href={runHref(project, name, run.parent_run_id)}
            scroll={false}
            className="font-mono text-mono-small text-brand-ink underline underline-offset-2"
          >
            {run.parent_run_id}
          </Link>
          <span className="text-ink-muted"> (a run of this function)</span>
        </Fact>
      )}
      <Fact label="Depth">{run.depth}</Fact>
      <Fact label="Request ID">
        <span className="inline-flex items-center gap-1">
          <span className="font-mono text-mono-small">{run.request_id}</span>
          <CopyButton value={run.request_id} label="Copy the request ID" />
        </span>
      </Fact>
    </dl>
  );
}

const streamLabels: Record<string, string> = {
  stdout: "out",
  stderr: "err",
  system: "orvano",
};

function RunLogs({ run }: { run: FunctionRunDetail }) {
  return (
    <section aria-labelledby="run-logs" className="flex flex-col gap-2">
      <h3 id="run-logs" className="text-body-strong text-ink">
        Logs
      </h3>
      {run.logs_dropped > 0 && (
        <p className="text-small text-ink-muted">
          {run.logs_dropped.toLocaleString()} lines were dropped because the run
          wrote more than Orvano keeps.
        </p>
      )}
      {!run.logs_complete && (
        <p className="text-small text-ink-muted">
          The logs may be incomplete: the run ended before every line was read.
        </p>
      )}
      {run.logs.length === 0 ? (
        <p className="text-body text-ink-muted">This run wrote no log.</p>
      ) : (
        <ol
          tabIndex={0}
          aria-label="Run log"
          className="flex flex-col divide-y divide-border rounded-md border border-border font-mono text-mono-small outline-none focus-visible:ring-2 focus-visible:ring-ring"
        >
          {run.logs.map((line, index) => (
            <RunLogLine key={index} line={line} />
          ))}
        </ol>
      )}
    </section>
  );
}

function RunLogLine({ line }: { line: FunctionRunLog }) {
  return (
    <li className="flex flex-col gap-1 p-2">
      <div className="flex flex-wrap gap-x-3 text-ink-muted">
        <time dateTime={line.at}>{formatLogTime(line.at)}</time>
        <span>{streamLabels[line.stream] ?? line.stream}</span>
        <span>{line.level}</span>
      </div>
      <p className="whitespace-pre-wrap break-all text-ink">
        <SafeText text={line.message} />
      </p>
      {line.fields && <FieldsToggle fields={line.fields} />}
    </li>
  );
}
