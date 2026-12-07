"use client";

import type { ReactNode } from "react";
import { OrvanoApiError } from "orvano";
import type { AuditEvent, Project } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
import { Button } from "@/components/ui/button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";

import { ActorLabel, actorTypeLabel } from "./actor-label";
import { formatTime, formatUtc } from "./audit-events";
import { ProjectName } from "./audit-table";

/** What the sheet shows: the event, a load in progress, a gone or malformed event, or a failure. */
export type SheetState =
  | { kind: "event"; event: AuditEvent }
  | { kind: "loading" }
  | { kind: "missing" }
  | { kind: "failed"; error: unknown; retry: () => void };

/** Which "Filter by" action was chosen. */
export type FilterBy = "actor" | "target" | "request";

/**
 * The side sheet of one event (spec 0014, AC-18): every field, the changed fields with their before and after values,
 * copy buttons for the IDs, and "Filter by" this actor, target or request. A gone event, or an `event` value that is
 * not a valid `aud_` ID, says so.
 */
export function AuditEventSheet({
  open,
  state,
  projects,
  onClose,
  onFilterBy,
  onCloseAutoFocus,
}: {
  open: boolean;
  state: SheetState;
  projects: Map<string, Project> | undefined;
  onClose: () => void;
  onFilterBy: (event: AuditEvent, by: FilterBy) => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  return (
    <Sheet open={open} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle>Audit event</SheetTitle>
          <SheetDescription className="font-mono text-mono-small">
            {state.kind === "event" ? state.event.action : "One audit event"}
          </SheetDescription>
        </SheetHeader>
        <div className="flex flex-col gap-6 overflow-y-auto px-4 pb-6">
          {state.kind === "loading" && (
            <p aria-busy="true" className="text-body text-ink-muted">
              Loading the event…
            </p>
          )}
          {state.kind === "missing" && (
            <p role="status" className="text-body text-ink">
              This event no longer exists. It may have been trimmed.
            </p>
          )}
          {state.kind === "failed" && (
            <div
              role="alert"
              className="flex flex-col items-start gap-3 rounded-md border border-danger bg-danger-subtle p-4 text-body text-ink"
            >
              <p>
                {state.error instanceof OrvanoApiError
                  ? state.error.detail
                  : "The event could not be loaded."}
              </p>
              <Button variant="secondary" onClick={state.retry}>
                Try again
              </Button>
            </div>
          )}
          {state.kind === "event" && (
            <EventDetails
              event={state.event}
              projects={projects}
              onFilterBy={onFilterBy}
            />
          )}
        </div>
      </SheetContent>
    </Sheet>
  );
}

function EventDetails({
  event,
  projects,
  onFilterBy,
}: {
  event: AuditEvent;
  projects: Map<string, Project> | undefined;
  onFilterBy: (event: AuditEvent, by: FilterBy) => void;
}) {
  const actorType = actorTypeLabel(event.actor.type).label;
  return (
    <>
      <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-3 pt-4 text-sm">
        <Row term="Time">
          <time dateTime={event.occurred_at} className="text-ink">
            {formatTime(event.occurred_at)}
          </time>
          <span className="block text-caption text-ink-muted">
            {formatUtc(event.occurred_at)}
          </span>
        </Row>
        <Row term="Actor">
          <ActorLabel actor={event.actor} />
          {event.actor.id && (
            <IdLine
              value={event.actor.id}
              label={`Copy ${actorType.toLowerCase()} ID`}
            />
          )}
        </Row>
        <Row term="Action">
          <span className="font-mono text-mono-small text-ink">
            {event.action}
          </span>
        </Row>
        <Row term="Target">
          <span className="text-ink">{event.target.type}</span>
          {event.target.id && (
            <IdLine value={event.target.id} label="Copy target ID" />
          )}
        </Row>
        <Row term="Project">
          <ProjectName id={event.project_id} projects={projects} />
        </Row>
        <Row term="IP address">
          <span className="font-mono text-mono-small text-ink">
            {event.ip ?? "—"}
          </span>
        </Row>
        <Row term="Request ID">
          {event.request_id ? (
            <IdLine value={event.request_id} label="Copy request ID" />
          ) : (
            <span className="text-ink-muted">None (made by a job)</span>
          )}
        </Row>
        <Row term="Event ID">
          <IdLine value={event.id} label="Copy event ID" />
        </Row>
      </dl>

      <Changes diff={event.diff} />

      <section
        aria-labelledby="audit-filter-by"
        className="flex flex-col gap-2"
      >
        <h3 id="audit-filter-by" className="text-h3 text-ink">
          Find related events
        </h3>
        <div className="flex flex-wrap gap-2">
          <Button
            variant="secondary"
            onClick={() => onFilterBy(event, "actor")}
          >
            Filter by this actor
          </Button>
          <Button
            variant="secondary"
            onClick={() => onFilterBy(event, "target")}
          >
            Filter by this target
          </Button>
          {event.request_id && (
            <Button
              variant="secondary"
              onClick={() => onFilterBy(event, "request")}
            >
              Filter by this request
            </Button>
          )}
        </div>
      </section>
    </>
  );
}

function Row({ term, children }: { term: string; children: ReactNode }) {
  return (
    <>
      <dt className="text-ink-muted">{term}</dt>
      <dd className="min-w-0">{children}</dd>
    </>
  );
}

function IdLine({ value, label }: { value: string; label: string }) {
  return (
    <span className="flex min-w-0 items-center gap-1">
      <span
        className="truncate font-mono text-mono-small text-ink"
        title={value}
      >
        {value}
      </span>
      <CopyButton value={value} label={label} />
    </span>
  );
}

/** A value as the table shows it: a string as text, anything else as compact JSON. */
function show(value: unknown): string {
  return typeof value === "string" ? value : JSON.stringify(value);
}

function Missing() {
  return (
    <>
      <span aria-hidden="true">—</span>
      <span className="sr-only">not set</span>
    </>
  );
}

/** A side of a diff as its fields: an object, or `null` when that side is empty. */
function fieldsOf(value: unknown): Record<string, unknown> | null {
  return typeof value === "object" && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

/** The changed fields: Field, Before and After, or the created or removed fields alone. */
function Changes({ diff }: { diff: AuditEvent["diff"] }) {
  if (!diff || (!fieldsOf(diff.before) && !fieldsOf(diff.after))) {
    return (
      <section className="flex flex-col gap-2">
        <h3 className="text-h3 text-ink">Changes</h3>
        <p className="text-body text-ink-muted">
          No field changes were recorded for this event.
        </p>
      </section>
    );
  }

  const before = fieldsOf(diff.before);
  const after = fieldsOf(diff.after);
  const heading = !before ? "Created with" : !after ? "Removed" : "Changes";
  const fields = [
    ...new Set([...Object.keys(before ?? {}), ...Object.keys(after ?? {})]),
  ];
  return (
    <section aria-labelledby="audit-changes" className="flex flex-col gap-2">
      <h3 id="audit-changes" className="text-h3 text-ink">
        {heading}
      </h3>
      <div className="overflow-x-auto rounded-md border border-border">
        <table className="w-full text-sm">
          <thead className="bg-surface-subtle text-left text-ink-muted">
            <tr>
              <th scope="col" className="px-3 py-2 font-medium">
                Field
              </th>
              {before && (
                <th scope="col" className="px-3 py-2 font-medium">
                  Before
                </th>
              )}
              {after && (
                <th scope="col" className="px-3 py-2 font-medium">
                  After
                </th>
              )}
            </tr>
          </thead>
          <tbody>
            {fields.map((field) => (
              <tr key={field} className="border-t border-border align-top">
                <th
                  scope="row"
                  className="px-3 py-2 text-left font-mono text-mono-small font-normal text-ink"
                >
                  {field}
                </th>
                {before && (
                  <td className="px-3 py-2 break-all text-ink">
                    {field in before ? show(before[field]) : <Missing />}
                  </td>
                )}
                {after && (
                  <td className="px-3 py-2 break-all text-ink">
                    {field in after ? show(after[field]) : <Missing />}
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}
