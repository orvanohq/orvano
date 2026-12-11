"use client";

import type { ReactNode } from "react";

import type { RealtimeInspectorEvent } from "@orvano/management";

import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";

import { clockTime } from "./inspector";

function Row({ term, children }: { term: string; children: ReactNode }) {
  return (
    <>
      <dt className="text-ink-muted">{term}</dt>
      <dd className="min-w-0 break-words text-ink">{children}</dd>
    </>
  );
}

/** One inspected event (spec 0050, AC-13): its fields and its `data` as formatted JSON. */
export function EventSheet({
  event,
  onClose,
  onCloseAutoFocus,
}: {
  event: RealtimeInspectorEvent | null;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  return (
    <Sheet open={event !== null} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle>{event?.type ?? "Event"}</SheetTitle>
          <SheetDescription className="font-mono text-mono-small">
            {event?.topic ?? "One realtime event"}
          </SheetDescription>
        </SheetHeader>
        {event && (
          <div className="flex flex-col gap-6 overflow-y-auto px-4 pb-6">
            <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-3 pt-4 text-sm">
              <Row term="ID">
                <span className="font-mono text-mono-small">{event.id}</span>
              </Row>
              <Row term="Time">
                <time dateTime={event.occurred_at}>
                  {clockTime(event.occurred_at)}
                </time>
                <span className="block text-caption text-ink-muted">
                  {event.occurred_at}
                </span>
              </Row>
              <Row term="Channels">
                <span className="font-mono text-mono-small">
                  {event.channels.join(", ")}
                </span>
              </Row>
              {event.truncated && (
                <Row term="Truncated">
                  Yes: the event was too large, so only its short form is shown.
                </Row>
              )}
            </dl>
            <div className="flex flex-col gap-2">
              <h3 className="text-h3 text-ink">Data</h3>
              <pre
                tabIndex={0}
                aria-label="Event data"
                className="max-h-96 overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small text-ink"
              >
                {JSON.stringify(event.data, null, 2)}
              </pre>
            </div>
          </div>
        )}
      </SheetContent>
    </Sheet>
  );
}
