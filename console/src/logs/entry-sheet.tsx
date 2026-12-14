"use client";

import Link from "next/link";
import type { ReactNode } from "react";

import type { LogEntry } from "@orvano/management";

import { formatTime, formatUtc } from "@/audit-log/audit-events";
import { CopyButton } from "@/components/copy-button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { runHref } from "@/functions/routes";
import { SafeText } from "@/functions/text";

import { FunctionName, serviceText } from "./entry";

function Row({ term, children }: { term: string; children: ReactNode }) {
  return (
    <>
      <dt className="text-ink-muted">{term}</dt>
      <dd className="min-w-0 break-all text-ink">{children}</dd>
    </>
  );
}

/** A value, or "None" when the entry has none. */
function Value({ value }: { value: string | number | null | undefined }) {
  return value === null || value === undefined ? (
    <span className="text-ink-muted">None</span>
  ) : (
    <SafeText text={String(value)} />
  );
}

/**
 * Every field of one entry (spec 0071, AC-5), opened from state: no operation reads one entry by ID. The page gives
 * focus back to the row's **Details** button, or to the list when the row is gone, through `onCloseAutoFocus`.
 */
export function EntrySheet({
  entry,
  project,
  names,
  onClose,
  onCloseAutoFocus,
}: {
  entry: LogEntry | null;
  project: string;
  names: ReadonlyMap<string, string>;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  return (
    <Sheet open={entry !== null} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle>Log entry</SheetTitle>
          <SheetDescription>
            {entry
              ? `${serviceText(entry.service)}, ${entry.level}, ${formatTime(entry.at)}`
              : "One log entry"}
          </SheetDescription>
        </SheetHeader>
        {entry && (
          <div className="flex flex-col gap-6 overflow-y-auto px-4 pb-6">
            <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-3 pt-4 text-sm">
              <Row term="Time">
                <time dateTime={entry.at}>{formatTime(entry.at)}</time>
                <span className="block text-caption text-ink-muted">
                  {formatUtc(entry.at)}
                </span>
              </Row>
              <Row term="Entry ID">{entry.id}</Row>
              <Row term="Service">{serviceText(entry.service)}</Row>
              <Row term="Level">{entry.level}</Row>
              <Row term="Request ID">
                {entry.request_id ? (
                  <span className="inline-flex items-center gap-1">
                    {entry.request_id}
                    <CopyButton
                      value={entry.request_id}
                      label={`Copy the request ID ${entry.request_id}`}
                    />
                  </span>
                ) : (
                  <Value value={null} />
                )}
              </Row>
              <Row term="Method">
                <Value value={entry.method} />
              </Row>
              <Row term="Route">
                <Value value={entry.route} />
              </Row>
              <Row term="Operation">
                <Value value={entry.operation} />
              </Row>
              <Row term="Status">
                <Value value={entry.status} />
              </Row>
              <Row term="Duration">
                <Value
                  value={
                    entry.duration_ms === null
                      ? null
                      : `${entry.duration_ms} ms`
                  }
                />
              </Row>
              <Row term="Error code">
                <Value value={entry.error_code} />
              </Row>
              <Row term="Caller">
                <Value
                  value={
                    entry.actor_type
                      ? [entry.actor_type, entry.actor_id]
                          .filter(Boolean)
                          .join(" ")
                      : null
                  }
                />
              </Row>
              <Row term="Function">
                {entry.function_id ? (
                  <FunctionName
                    project={project}
                    id={entry.function_id}
                    names={names}
                  />
                ) : (
                  <Value value={null} />
                )}
              </Row>
              <Row term="Run">
                {entry.run_id ? (
                  <RunLink
                    project={project}
                    run={entry.run_id}
                    name={
                      entry.function_id
                        ? names.get(entry.function_id)
                        : undefined
                    }
                  />
                ) : (
                  <Value value={null} />
                )}
              </Row>
              <Row term="Stream">
                <Value value={entry.stream} />
              </Row>
              <Row term="Outcome">
                <Value value={entry.outcome} />
              </Row>
            </dl>
            <section className="flex flex-col gap-2">
              <h3 className="text-h3 text-ink">Message</h3>
              <pre className="overflow-auto rounded-md bg-surface-subtle p-2 font-mono text-mono-small whitespace-pre-wrap break-all text-ink">
                <SafeText text={entry.message} />
              </pre>
            </section>
            {entry.fields && (
              <section className="flex flex-col gap-2">
                <h3 className="text-h3 text-ink">Fields</h3>
                <pre className="overflow-auto rounded-md bg-surface-subtle p-2 font-mono text-mono-small whitespace-pre-wrap break-all text-ink">
                  <SafeText text={JSON.stringify(entry.fields, null, 2)} />
                </pre>
              </section>
            )}
          </div>
        )}
      </SheetContent>
    </Sheet>
  );
}

/** The run's sheet on its function's Runs tab, or the run ID as text when the function's name is unknown. */
function RunLink({
  project,
  run,
  name,
}: {
  project: string;
  run: string;
  name: string | undefined;
}) {
  if (!name) {
    return <span>{run}</span>;
  }
  return (
    <Link
      href={runHref(project, name, run)}
      className="text-brand-ink underline underline-offset-2"
    >
      {run}
    </Link>
  );
}
