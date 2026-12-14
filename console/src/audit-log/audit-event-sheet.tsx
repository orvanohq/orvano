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

import { DiffView } from "@/components/audit/diff-view";
import { ViaTag } from "@/components/audit/via-tag";

import { ActorLabel, actorTypeLabel } from "./actor-label";
import { formatUtc } from "@/lib/time";
import { ProjectName } from "./audit-table";
import { When } from "@/components/when";
import { Loading } from "@/components/states/loading";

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
          {state.kind === "loading" && <Loading thing="the event" />}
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
          <When value={event.occurred_at} className="text-ink" />
          <span className="block text-caption text-ink-muted">
            {formatUtc(event.occurred_at)}
          </span>
        </Row>
        <Row term="Actor">
          <span className="flex flex-wrap items-center gap-2">
            <ActorLabel actor={event.actor} />
            {event.actor.type === "agent" && (
              <ViaTag mcpTool={event.mcp_tool} />
            )}
          </span>
          {event.actor.id && (
            <IdLine
              value={event.actor.id}
              label={`Copy ${actorType.toLowerCase()} ID`}
            />
          )}
        </Row>
        {event.actor.type === "agent" && (
          <Row term="Via">
            {event.mcp_tool ? (
              <span className="text-ink">
                MCP, tool{" "}
                <span className="font-mono text-mono-small">
                  {event.mcp_tool}
                </span>
              </span>
            ) : (
              <span className="text-ink">API</span>
            )}
          </Row>
        )}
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

      <DiffView diff={event.diff} />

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
