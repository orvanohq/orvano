import { CheckCircle2, Loader2 } from "lucide-react";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";
import { useEffect, useRef, useState } from "react";

import type { DbBackup, DbRestore, RestoreId } from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { TypeToConfirm } from "@/components/type-to-confirm";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { whenText } from "@/lib/time";

import {
  dbBackupKindLabels,
  isOpen,
  restoreFailure,
  useRestoreBackup,
  useRestorePreview,
} from "./backups";

const digits = new Intl.NumberFormat("en");

/**
 * Restore (spec 0092, AC-21): the dry run's tables, what a restore does, the project's name typed, then the restore
 * followed until it ends (the page follows it, so closing the dialog loses nothing) with its tables, rows and safety
 * backup, or the failure as a sentence.
 */
export function RestoreDialog({
  project,
  projectName,
  backup,
  restoreId,
  restore,
  restoreError,
  retryRestoreRead,
  onStarted,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  projectName: string;
  /** The backup to restore from; null while the dialog is closed. */
  backup: DbBackup | null;
  /** The restore the page follows, if any. */
  restoreId: RestoreId | null;
  restore: DbRestore | null;
  restoreError: Error | null;
  retryRestoreRead: () => void;
  onStarted: (id: RestoreId) => void;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  // A new opening starts at the confirm step; the step moves on only for the restore asked for here.
  const [shownFor, setShownFor] = useState<DbBackup | null>(null);
  const [startedHere, setStartedHere] = useState<RestoreId | null>(null);
  if (shownFor !== backup) {
    setShownFor(backup);
    setStartedHere(null);
  }
  const following = startedHere !== null && startedHere === restoreId;

  const start = useRestoreBackup(project);
  const preview = useRestorePreview(
    project,
    backup !== null && !following ? backup.id : null,
  );

  const progress = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (following) {
      progress.current?.focus();
    }
  }, [following]);

  const confirm = () => {
    if (backup === null) {
      return;
    }
    start.reset();
    start.mutate(backup.id, {
      onSuccess: (queued) => {
        setStartedHere(queued.id);
        onStarted(queued.id);
      },
    });
  };

  return (
    <Dialog
      open={backup !== null}
      onOpenChange={(open) => {
        if (!open && !start.isPending) {
          start.reset();
          onClose();
        }
      }}
    >
      <DialogContent size="lg" onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>Restore this project&apos;s rows</DialogTitle>
          <DialogDescription>
            {backup
              ? `From the ${(dbBackupKindLabels[backup.kind] ?? backup.kind).toLowerCase()} backup of ${whenText(backup.created_at)}.`
              : ""}
          </DialogDescription>
        </DialogHeader>
        {following ? (
          <div
            ref={progress}
            tabIndex={-1}
            role="status"
            className="flex flex-col gap-3 outline-none"
          >
            <RestoreProgress
              restore={restore}
              error={restoreError}
              retry={retryRestoreRead}
            />
          </div>
        ) : preview.isPending ? (
          <Loading thing="the tables this restore replaces" />
        ) : preview.isError ? (
          <LoadError
            error={preview.error}
            retry={() => void preview.refetch()}
          />
        ) : (
          <div className="flex flex-col gap-4">
            <p className="text-body text-ink">
              Orvano first backs up the current rows. Then it replaces the
              current rows of every table below with the rows in this backup.
              Tables, columns and files stay as they are.
            </p>
            {preview.data.length === 0 ? (
              <p className="text-body text-ink-muted">
                This project has no tables, so no rows are replaced.
              </p>
            ) : (
              <div className="flex flex-col gap-2">
                <h3 id="replaced-tables" className="text-small font-medium">
                  Tables whose rows are replaced
                </h3>
                <ul
                  aria-labelledby="replaced-tables"
                  className="flex max-h-48 flex-col gap-1 overflow-y-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small text-ink"
                >
                  {preview.data.map((name) => (
                    <li key={name}>{name}</li>
                  ))}
                </ul>
              </div>
            )}
            <TypeToConfirm
              resourceName={projectName}
              actionLabel={start.isPending ? "Starting…" : "Restore rows"}
              help="Rows written since this backup leave these tables, and stay in the backup taken first."
              disabled={start.isPending}
              onConfirm={confirm}
            >
              <FormAlert
                message={start.isError ? messageFor(start.error) : null}
              />
            </TypeToConfirm>
          </div>
        )}
        {following && (
          <DialogFooter>
            <Button type="button" variant="secondary" onClick={onClose}>
              Close
            </Button>
          </DialogFooter>
        )}
      </DialogContent>
    </Dialog>
  );
}

function RestoreProgress({
  restore,
  error,
  retry,
}: {
  restore: DbRestore | null;
  error: Error | null;
  retry: () => void;
}) {
  if (error && (restore === null || isOpen(restore))) {
    return <LoadError error={error} retry={retry} />;
  }
  if (restore === null || isOpen(restore)) {
    return (
      <p className="flex items-center gap-2 text-body text-ink">
        <Loader2 aria-hidden="true" className="size-4 animate-spin" />
        Restoring the rows… You can close this dialog; the page keeps following
        the restore.
      </p>
    );
  }
  if (restore.status !== "succeeded") {
    return (
      <div className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
        <p className="font-semibold">The restore failed</p>
        <p>{restoreFailure(restore.failure_reason)}</p>
      </div>
    );
  }
  return (
    <>
      <p className="flex items-center gap-2 text-body font-medium text-ink">
        <CheckCircle2 aria-hidden="true" className="size-4 text-success" />
        The rows are restored.
      </p>
      <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-2 text-body">
        <dt className="text-ink-muted">Tables</dt>
        <dd className="text-ink tabular-nums">
          {digits.format(restore.tables ?? 0)}
        </dd>
        <dt className="text-ink-muted">Rows</dt>
        <dd className="text-ink tabular-nums">
          {digits.format(restore.rows ?? 0)}
        </dd>
        {restore.safety_backup_id && (
          <>
            <dt className="text-ink-muted">Safety backup</dt>
            <dd className="font-mono text-mono-small break-all text-ink">
              {restore.safety_backup_id}
            </dd>
          </>
        )}
      </dl>
      <p className="text-small text-ink-muted">
        The rows from before the restore are in the safety backup, listed as
        Before a restore.
      </p>
    </>
  );
}

function messageFor(error: unknown): FormMessage {
  if (error instanceof OrvanoApiError) {
    return { title: error.detail, body: error.hint };
  }
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  return { title: "Something went wrong", body: "Try again." };
}
