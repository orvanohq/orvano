import { AlertTriangle, Plus, Zap } from "lucide-react";
import { Link } from "@/router/navigation";
import { useQueryClient } from "@tanstack/react-query";
import { useRef, useState } from "react";

import type { FunctionTrigger } from "@orvano/management";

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
import { cn } from "@/lib/utils";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { useEventTypesQuery } from "@/webhooks/webhooks";

import {
  focusFunctionHeading,
  FunctionPage,
  type FunctionTabProps,
} from "../function-page";
import { ProblemAlert } from "../problem-alert";
import { isStale } from "../problems";
import { runHref } from "../routes";
import { outcomeText } from "../runs/runs";
import { TriggerDialog } from "./trigger-dialog";
import {
  deleteTrigger,
  triggersKey,
  updateTrigger,
  useTriggersQuery,
} from "./triggers";
import { When } from "@/components/when";
import { usePaletteAction, paletteOpener } from "@/palette/intent";

/** The Triggers tab (spec 0068, AC-13). Every role reads it; developers and admins change it. */
export function TriggersTab() {
  return (
    <FunctionPage readOnlyNote="You can see this function's triggers. Developers and admins add, change and delete them.">
      {(props) => <Triggers {...props} />}
    </FunctionPage>
  );
}

function Triggers({ project, fn, canChange }: FunctionTabProps) {
  const client = useQueryClient();
  const triggers = useTriggersQuery(project, fn.name);
  const types = useEventTypesQuery(project);
  const list = triggers.data?.data ?? [];
  const [editing, setEditing] = useState<FunctionTrigger | "new" | null>(null);
  const [removing, setRemoving] = useState<FunctionTrigger | null>(null);
  const [switching, setSwitching] = useState<string | null>(null);
  const [status, setStatus] = useState("");
  const [error, setError] = useState<unknown>(null);
  const opener = useRef<HTMLElement | null>(null);

  const refresh = () =>
    client.invalidateQueries({ queryKey: triggersKey(project, fn.name) });

  const toggle = async (trigger: FunctionTrigger) => {
    const enabled = !trigger.enabled;
    setSwitching(trigger.id);
    setError(null);
    setStatus("");
    // Shows the new position at once and puts the old one back on failure (AC-13).
    client.setQueryData(
      triggersKey(project, fn.name),
      (old: { data: FunctionTrigger[] } | undefined) =>
        old && {
          data: old.data.map((t) =>
            t.id === trigger.id ? { ...t, enabled } : t,
          ),
        },
    );
    try {
      await updateTrigger(project, fn.name, trigger.id, { enabled });
      setStatus(enabled ? "The trigger is on." : "The trigger is off.");
    } catch (failure) {
      setError(failure);
    } finally {
      setSwitching(null);
      await refresh();
    }
  };

  const remove = async (trigger: FunctionTrigger) => {
    setError(null);
    setStatus("");
    try {
      await deleteTrigger(project, fn.name, trigger.id);
      setStatus("The trigger was deleted.");
    } catch (failure) {
      setError(failure);
      if (!isStale(failure)) {
        return;
      }
    }
    await refresh();
  };

  const opened = (from: HTMLElement) => {
    opener.current = from;
    setStatus("");
    setError(null);
  };

  // The command palette's Add trigger runs the button's own function, once the event types are read (spec 0088).
  usePaletteAction(
    "functions.add_trigger",
    () => {
      const from = paletteOpener("functions.add_trigger");
      if (from) {
        opened(from);
      }
      setEditing("new");
    },
    {
      enabled: canChange,
      target: fn.name,
      ready: types.data !== undefined || types.isError,
    },
  );

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center gap-3">
        <h2 className="flex-1 text-h2 text-ink">
          Triggers{triggers.data ? ` (${list.length})` : ""}
        </h2>
        {canChange && (
          <Button
            disabled={!types.data && !types.isError}
            data-palette-opener="functions.add_trigger"
            onClick={(event) => {
              opened(event.currentTarget);
              setEditing("new");
            }}
          >
            <Plus aria-hidden="true" data-icon="inline-start" />
            Add trigger
          </Button>
        )}
      </div>
      <p role="status" className="text-small text-ink empty:hidden">
        {status}
      </p>
      <ProblemAlert error={error} />
      {triggers.isPending ? (
        <TableSkeleton label="Loading the triggers" />
      ) : triggers.isError ? (
        <LoadError
          error={triggers.error}
          retry={() => void triggers.refetch()}
        />
      ) : list.length === 0 ? (
        <EmptyState icon={Zap} title="No triggers yet">
          Add a trigger to run {fn.name} by itself: when a row changes, a user
          signs up, a file arrives, or on a schedule.
        </EmptyState>
      ) : (
        <TableScroll label="Triggers">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Kind</TableHead>
                <TableHead>Runs on</TableHead>
                <TableHead>Description</TableHead>
                <TableHead>On</TableHead>
                <TableHead>Next run</TableHead>
                <TableHead>Last run</TableHead>
                {canChange && (
                  <TableHead>
                    <span className="sr-only">Actions</span>
                  </TableHead>
                )}
              </TableRow>
            </TableHeader>
            <TableBody>
              {list.map((trigger) => (
                <TableRow key={trigger.id}>
                  <TableCell className="text-ink">
                    {trigger.kind === "cron" ? "Schedule" : "Event"}
                  </TableCell>
                  <TableCell className="max-w-72 whitespace-normal">
                    <RunsOn trigger={trigger} />
                  </TableCell>
                  <TableCell className="max-w-56 truncate text-ink">
                    {trigger.description ?? (
                      <span className="text-ink-muted">None</span>
                    )}
                  </TableCell>
                  <TableCell>
                    <OnSwitch
                      on={trigger.enabled}
                      label={`On: ${triggerName(trigger)}`}
                      disabled={!canChange || switching === trigger.id}
                      onToggle={() => void toggle(trigger)}
                    />
                  </TableCell>
                  <TableCell className="text-ink">
                    {trigger.next_run_at ? (
                      <When value={trigger.next_run_at} />
                    ) : (
                      <span className="text-ink-muted">None</span>
                    )}
                  </TableCell>
                  <TableCell className="text-ink">
                    {trigger.last_run ? (
                      <Link
                        href={runHref(project, fn.name, trigger.last_run.id)}
                        className="text-brand-ink underline underline-offset-2"
                      >
                        {outcomeText(trigger.last_run.outcome)},{" "}
                        <When value={trigger.last_run.started_at} />
                      </Link>
                    ) : (
                      <span className="text-ink-muted">Never</span>
                    )}
                  </TableCell>
                  {canChange && (
                    <TableCell>
                      <div className="flex justify-end gap-2">
                        <Button
                          variant="secondary"
                          size="sm"
                          disabled={!types.data && !types.isError}
                          aria-label={`Edit trigger: ${triggerName(trigger)}`}
                          onClick={(event) => {
                            opened(event.currentTarget);
                            setEditing(trigger);
                          }}
                        >
                          Edit
                        </Button>
                        <Button
                          variant="ghost"
                          size="sm"
                          aria-label={`Delete trigger: ${triggerName(trigger)}`}
                          onClick={(event) => {
                            opened(event.currentTarget);
                            setRemoving(trigger);
                          }}
                        >
                          Delete
                        </Button>
                      </div>
                    </TableCell>
                  )}
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableScroll>
      )}
      {canChange && editing !== null && (
        <TriggerDialog
          key={editing === "new" ? "new" : editing.id}
          project={project}
          name={fn.name}
          open
          onOpenChange={(next) => !next && setEditing(null)}
          editing={editing === "new" ? null : editing}
          types={types.data?.data ?? []}
          onSaved={setStatus}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            if (opener.current?.isConnected) {
              opener.current.focus();
            } else {
              focusFunctionHeading();
            }
          }}
        />
      )}
      <ConfirmDialog
        open={removing !== null}
        onOpenChange={(next) => !next && setRemoving(null)}
        title="Delete this trigger?"
        description={`${fn.name} no longer runs by it, and its queued runs are dropped. This cannot be undone.`}
        action="Delete trigger"
        destructive
        onConfirm={async () => {
          if (removing) {
            await remove(removing);
          }
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (opener.current?.isConnected) {
            opener.current.focus();
          } else {
            focusFunctionHeading();
          }
        }}
      />
    </div>
  );
}

/** A trigger's name for screen readers: its description, else what it runs on (spec 0068 verify). */
function triggerName(trigger: FunctionTrigger): string {
  if (trigger.description) {
    return trigger.description;
  }
  return trigger.kind === "cron"
    ? `schedule ${trigger.cron ?? ""} in ${trigger.time_zone ?? "UTC"}`
    : `events ${(trigger.events ?? []).join(", ")}`;
}

function RunsOn({ trigger }: { trigger: FunctionTrigger }) {
  return (
    <div className="flex flex-col gap-1">
      {trigger.kind === "cron" ? (
        <span className="text-ink">
          <code className="font-mono text-mono-small">{trigger.cron}</code> in{" "}
          {trigger.time_zone ?? "UTC"}
        </span>
      ) : (
        <ul className="flex flex-wrap gap-1">
          {(trigger.events ?? []).map((pattern) => (
            <li
              key={pattern}
              className="rounded-sm bg-surface-subtle px-1.5 font-mono text-mono-small text-ink"
            >
              {pattern}
            </li>
          ))}
        </ul>
      )}
      {trigger.dropped_firings > 0 && (
        <span className="inline-flex items-center gap-1 text-small text-ink">
          <AlertTriangle aria-hidden="true" className="size-4 text-warning" />
          {trigger.dropped_firings.toLocaleString()}{" "}
          {trigger.dropped_firings === 1 ? "firing was" : "firings were"}{" "}
          dropped: too many waited at once.
        </span>
      )}
    </div>
  );
}

/** An on and off switch with its state in words beside it (AC-13, AC-20). */
function OnSwitch({
  on,
  label,
  disabled,
  onToggle,
}: {
  on: boolean;
  label: string;
  disabled: boolean;
  onToggle: () => void;
}) {
  return (
    <button
      type="button"
      role="switch"
      aria-checked={on}
      aria-label={label}
      disabled={disabled}
      onClick={onToggle}
      className="inline-flex items-center gap-2 rounded-md text-small text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 disabled:cursor-not-allowed disabled:opacity-70"
    >
      <span
        aria-hidden="true"
        className={cn(
          "relative inline-flex h-5 w-9 shrink-0 rounded-full border border-border transition-colors",
          on ? "bg-primary" : "bg-surface-subtle",
        )}
      >
        <span
          className={cn(
            "absolute top-0.5 size-3.5 rounded-full bg-background shadow-sm transition-transform",
            on ? "translate-x-4" : "translate-x-0.5",
          )}
        />
      </span>
      {on ? "On" : "Off"}
    </button>
  );
}
