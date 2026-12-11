"use client";

import {
  Activity,
  CircleAlert,
  CirclePause,
  CircleStop,
  Loader,
} from "lucide-react";
import type { LucideIcon } from "lucide-react";
import { useId, useRef, useState, type FormEvent } from "react";

import type { RealtimeInspectorEvent } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { waitInWords } from "@/lib/api/client";
import { SettingsSection } from "@/project-settings/settings-section";

import { channelProblem } from "./channel";
import { EventSheet } from "./event-sheet";
import {
  maxRows,
  useInspector,
  type EventKind,
  type InspectorStatus,
} from "./inspector";
import { InspectorTable } from "./inspector-table";

const eventKinds: { value: EventKind; label: string }[] = [
  { value: "all", label: "All" },
  { value: "created", label: "Created" },
  { value: "updated", label: "Updated" },
  { value: "deleted", label: "Deleted" },
  { value: "account", label: "Account" },
];

function statusText(
  status: InspectorStatus,
  retryIn: number | null,
): {
  text: string;
  icon: LucideIcon;
} | null {
  switch (status) {
    case "starting":
      return { text: "Starting", icon: Loader };
    case "live":
      return { text: "Live", icon: Activity };
    case "catching-up":
      return { text: "Catching up", icon: Activity };
    case "paused":
      return { text: "Paused", icon: CirclePause };
    case "busy":
      return {
        text: `Busy: the server is answering many reads. Trying again in ${waitInWords(retryIn ?? 1)}.`,
        icon: CircleAlert,
      };
    case "expired":
      return { text: "Expired", icon: CircleStop };
    case "stopped":
      return { text: "Stopped", icon: CircleStop };
    case "failed":
      return { text: "Stopped by an error", icon: CircleAlert };
    default:
      return null;
  }
}

/**
 * Live events (spec 0050, AC-13): an audited operator view of the project's row, file and account events, read from
 * the event log. Developers and admins start it; viewers get a note.
 */
export function InspectorSection({ project }: { project: string }) {
  const id = useId();
  const canInspect = hasRole(useRole(), "developer");
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Live events"
      description="Every row, file and account event of this project as it happens, past every table and bucket rule. Each start is written to the audit log."
    >
      {canInspect ? (
        <Inspector project={project} />
      ) : (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          Live events need the developer role. Ask an admin if you need them.
        </p>
      )}
    </SettingsSection>
  );
}

function Inspector({ project }: { project: string }) {
  const inspector = useInspector(project);
  const fieldId = useId();
  const [channel, setChannel] = useState("");
  const [events, setEvents] = useState<EventKind>("all");
  const [channelError, setChannelError] = useState<string | null>(null);
  const [open, setOpen] = useState<RealtimeInspectorEvent | null>(null);
  const opener = useRef<HTMLElement | null>(null);
  const startButton = useRef<HTMLButtonElement>(null);

  const { status } = inspector;
  const reading =
    status === "starting" ||
    status === "live" ||
    status === "catching-up" ||
    status === "busy";
  const hasSession = reading || status === "paused";
  const shown = statusText(status, inspector.retryIn);

  const apply = (e: FormEvent) => {
    e.preventDefault();
    const text = channel.trim();
    const problem = text === "" ? null : channelProblem(text);
    setChannelError(problem);
    if (!problem) {
      inspector.applyFilter({ channel: text, events });
    }
  };

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center gap-2">
        {!hasSession && (
          <Button ref={startButton} onClick={() => void inspector.start()}>
            {status === "expired" || status === "failed" || status === "stopped"
              ? "Start again"
              : "Start"}
          </Button>
        )}
        {reading && (
          <Button
            variant="secondary"
            disabled={status === "starting"}
            onClick={inspector.pause}
          >
            Pause
          </Button>
        )}
        {status === "paused" && (
          <Button variant="secondary" onClick={inspector.resume}>
            Resume
          </Button>
        )}
        <Button
          variant="secondary"
          disabled={inspector.rows.length === 0}
          onClick={inspector.clear}
        >
          Clear
        </Button>
        {hasSession && (
          <Button variant="secondary" onClick={inspector.stop}>
            Stop
          </Button>
        )}
        <p
          role="status"
          className="ml-1 flex items-center gap-2 text-small text-ink"
        >
          {shown && (
            <>
              <shown.icon
                aria-hidden="true"
                className="size-4 text-ink-muted"
              />
              {shown.text}
            </>
          )}
        </p>
      </div>

      {status === "expired" && (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          The inspector stopped after an hour. Start again to keep watching.
        </p>
      )}
      {status === "failed" && inspector.problem && (
        <p
          role="alert"
          className="rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink"
        >
          {inspector.problem}
        </p>
      )}

      <form
        onSubmit={apply}
        className="flex flex-wrap items-end gap-3"
        aria-label="Event filters"
      >
        <div className="flex flex-col gap-1.5">
          <Label htmlFor={`${fieldId}-channel`} className="text-ink">
            Channel
          </Label>
          <Input
            id={`${fieldId}-channel`}
            value={channel}
            placeholder="db.notes"
            className="w-64 font-mono"
            aria-invalid={channelError ? true : undefined}
            aria-describedby={
              channelError
                ? `${fieldId}-channel-error`
                : `${fieldId}-channel-hint`
            }
            onChange={(e) => setChannel(e.target.value)}
          />
          {channelError ? (
            <p
              id={`${fieldId}-channel-error`}
              className="max-w-64 text-caption text-danger"
            >
              {channelError}
            </p>
          ) : (
            <p
              id={`${fieldId}-channel-hint`}
              className="max-w-64 text-caption text-ink-muted"
            >
              Empty for every channel.
            </p>
          )}
        </div>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor={`${fieldId}-events`} className="text-ink">
            Events
          </Label>
          <Select
            value={events}
            onValueChange={(value) => setEvents(value as EventKind)}
          >
            <SelectTrigger id={`${fieldId}-events`} className="w-40">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              {eventKinds.map((kind) => (
                <SelectItem key={kind.value} value={kind.value}>
                  {kind.label}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
          <p className="text-caption text-ink-muted">&nbsp;</p>
        </div>
        <div className="flex flex-col gap-1.5">
          <Button type="submit" variant="secondary">
            Apply
          </Button>
          <p className="text-caption text-ink-muted">&nbsp;</p>
        </div>
      </form>

      {inspector.dropped && (
        <p className="text-small text-ink-muted">
          Showing the newest {maxRows} events. Older ones were dropped from this
          list.
        </p>
      )}
      {inspector.rows.length === 0 ? (
        <p className="text-body text-ink-muted">
          {hasSession
            ? "Waiting for events. Write a row or upload a file to see one here."
            : "Start the inspector to watch this project's events."}
        </p>
      ) : (
        <InspectorTable
          rows={inspector.rows}
          onOpen={(event, from) => {
            opener.current = from;
            setOpen(event);
          }}
        />
      )}
      <EventSheet
        event={open}
        onClose={() => setOpen(null)}
        onCloseAutoFocus={(e) => {
          e.preventDefault();
          if (opener.current?.isConnected) {
            opener.current.focus();
          } else {
            startButton.current?.focus();
          }
        }}
      />
    </div>
  );
}
