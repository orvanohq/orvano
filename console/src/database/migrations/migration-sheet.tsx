"use client";

import { OrvanoApiError } from "orvano";
import { useRef, useState, type ReactNode } from "react";

import type { Migration } from "@orvano/management";

import { ActorLabel } from "@/audit-log/actor-label";
import { formatTime } from "@/audit-log/audit-events";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { ConfirmDialog } from "@/members/confirm-dialog";

import { problemWords } from "../field-errors";
import {
  ChangeLines,
  StrayWarnings,
  WarningBadge,
} from "../review/change-lines";
import { SqlBlock } from "../review/sql-block";
import { useMigrationFlow } from "../review/use-migration-flow";

import { canReplan, isDeadPlan, isOpenPlan, statusBadge } from "./migrations";

/** What the sheet shows: the migration, a load in progress, a gone or malformed ID, or a failure. */
export type MigrationSheetState =
  | { kind: "migration"; migration: Migration }
  | { kind: "loading" }
  | { kind: "missing" }
  | { kind: "failed"; error: unknown; retry: () => void };

/**
 * One migration in a side sheet (spec 0034, AC-15): its diff (the change lines and the numbered SQL), its warnings,
 * names to confirm, versions and who planned and applied it. A planned one offers Apply and Discard to developers; a
 * stale or expired one Discard and Plan again (never over `set_rules`).
 */
export function MigrationSheet({
  open,
  state,
  canChange,
  onClose,
  onDiscard,
  onCloseAutoFocus,
}: {
  open: boolean;
  state: MigrationSheetState;
  canChange: boolean;
  onClose: () => void;
  onDiscard: (migration: Migration) => Promise<void>;
  onCloseAutoFocus: (event: Event) => void;
}) {
  return (
    <Sheet open={open} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-2xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle>Migration</SheetTitle>
          <SheetDescription>
            {state.kind === "migration"
              ? (state.migration.description ?? "No description")
              : "One migration of this project"}
          </SheetDescription>
        </SheetHeader>
        <div className="flex flex-col gap-6 overflow-y-auto px-4 pb-6">
          {state.kind === "loading" && (
            <p aria-busy="true" className="pt-4 text-body text-ink-muted">
              Loading the migration…
            </p>
          )}
          {state.kind === "missing" && (
            <p role="status" className="pt-4 text-body text-ink">
              Migration not found. It may have been discarded, or the link is
              wrong.
            </p>
          )}
          {state.kind === "failed" && (
            <div
              role="alert"
              className="mt-4 flex flex-col items-start gap-3 rounded-md border border-danger bg-danger-subtle p-4 text-body text-ink"
            >
              <p>{problemWords(state.error).title}</p>
              <Button variant="secondary" onClick={state.retry}>
                Try again
              </Button>
            </div>
          )}
          {state.kind === "migration" && (
            <Details
              migration={state.migration}
              canChange={canChange}
              onDiscard={onDiscard}
            />
          )}
        </div>
      </SheetContent>
    </Sheet>
  );
}

function Details({
  migration,
  canChange,
  onDiscard,
}: {
  migration: Migration;
  canChange: boolean;
  onDiscard: (migration: Migration) => Promise<void>;
}) {
  const flow = useMigrationFlow();
  const status = statusBadge(migration);
  const applyButton = useRef<HTMLButtonElement>(null);
  const againButton = useRef<HTMLButtonElement>(null);
  const discardButton = useRef<HTMLButtonElement>(null);
  const [discarding, setDiscarding] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const open = isOpenPlan(migration);
  const dead = isDeadPlan(migration);
  const replannable = canReplan(migration);

  return (
    <>
      <div className="flex flex-wrap items-center gap-2 pt-4">
        <Badge variant={status.variant}>{status.label}</Badge>
        {migration.destructive && <WarningBadge kind="destructive" />}
      </div>

      {canChange && (open || dead) && (
        <section aria-label="Actions" className="flex flex-col gap-2">
          <div className="flex flex-wrap gap-2">
            {open && (
              <Button
                ref={applyButton}
                onClick={() =>
                  flow.review(migration, { origin: applyButton.current })
                }
              >
                Apply
              </Button>
            )}
            {dead && replannable && (
              <Button
                ref={againButton}
                onClick={() =>
                  void flow.planAgain(migration, {
                    origin: againButton.current,
                  })
                }
              >
                Plan again
              </Button>
            )}
            <Button
              ref={discardButton}
              variant="secondary"
              onClick={() => setDiscarding(true)}
            >
              Discard
            </Button>
          </div>
          {dead && !replannable && (
            <p className="text-small text-ink-muted">
              This plan sets table rules. Make the change again on the
              Permissions tab, so it starts from the rules saved now.
            </p>
          )}
          {failure && (
            <p
              role="alert"
              className="rounded-md border border-danger bg-danger-subtle px-3 py-2 text-small text-ink"
            >
              {failure}
            </p>
          )}
        </section>
      )}

      <section
        aria-labelledby="migration-changes"
        className="flex flex-col gap-2"
      >
        <h3 id="migration-changes" className="text-body-strong text-ink">
          Changes
        </h3>
        <ChangeLines
          operations={migration.operations}
          warnings={migration.warnings}
        />
        <StrayWarnings
          count={migration.operations.length}
          warnings={migration.warnings}
        />
      </section>

      <SqlBlock statements={migration.sql} />

      <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-3 text-small">
        {migration.confirm.length > 0 && (
          <Row term="Names to confirm">
            <span className="font-mono text-mono-small text-ink">
              {migration.confirm.join(", ")}
            </span>
          </Row>
        )}
        <Row term="Base version">
          <span className="text-ink">{migration.base_version}</span>
        </Row>
        <Row term="Version">
          <span className="text-ink">{migration.version ?? "Not applied"}</span>
        </Row>
        <Row term="Planned">
          <ActorLabel actor={migration.planned_by} />
          <time
            dateTime={migration.created_at}
            className="block text-ink-muted"
          >
            {formatTime(migration.created_at)}
          </time>
        </Row>
        <Row term="Applied">
          {migration.applied_by && migration.applied_at ? (
            <>
              <ActorLabel actor={migration.applied_by} />
              <time
                dateTime={migration.applied_at}
                className="block text-ink-muted"
              >
                {formatTime(migration.applied_at)}
              </time>
            </>
          ) : (
            <span className="text-ink-muted">Not applied</span>
          )}
        </Row>
        {migration.status !== "applied" && (
          <Row term={migration.status === "expired" ? "Expired" : "Expires"}>
            <time dateTime={migration.expires_at} className="text-ink">
              {formatTime(migration.expires_at)}
            </time>
          </Row>
        )}
      </dl>

      <ConfirmDialog
        open={discarding}
        onOpenChange={setDiscarding}
        title="Discard this plan?"
        description="It is removed for good. Nothing in the schema changes. You can plan the same change again later."
        action="Discard plan"
        destructive
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (discardButton.current?.isConnected) {
            discardButton.current.focus();
          }
        }}
        onConfirm={async () => {
          setFailure(null);
          try {
            await onDiscard(migration);
          } catch (error) {
            if (
              error instanceof OrvanoApiError &&
              (error.code === "db.migration_not_found" ||
                error.code === "db.migration_not_planned")
            ) {
              setFailure(
                "This plan was already applied or discarded elsewhere.",
              );
            } else {
              setFailure(problemWords(error).title);
            }
          }
        }}
      />
    </>
  );
}

function Row({ term, children }: { term: string; children: ReactNode }) {
  return (
    <>
      <dt className="font-medium text-ink-muted">{term}</dt>
      <dd className="min-w-0">{children}</dd>
    </>
  );
}
