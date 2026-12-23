import { ReadOnlyNote } from "@/components/read-only-note";
import { LoadMore } from "@/components/load-more";
import { DatabaseBackup, Loader2 } from "lucide-react";
import { useMemo, useRef, useState } from "react";

import type { DbBackup, RestoreId } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";
import { Badge } from "@/components/ui/badge";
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
import { When } from "@/components/when";
import { useNow, whenText } from "@/lib/time";
import { usePaletteAction } from "@/palette/intent";
import { useProject } from "@/projects/projects";
import { useGuardedProjectId } from "@/shell/project-guard";
import { formatBytes } from "@/storage/sizes";

import { Link } from "@/router/navigation";

import { databasesHref } from "../routes";

import {
  backupFailureText,
  dbBackupKindLabels,
  isOpen,
  notRestorableReason,
  restoreFailure,
  useBackUpProject,
  useDbBackup,
  useDbBackups,
  useDbRestore,
} from "./backups";
import { RestoreDialog } from "./restore-dialog";

const headingId = "backups-heading";

/**
 * The Database Backups page (spec 0092, AC-21; linked from the Databases page since spec 0094, AC-26): the backups that hold this project's rows, Back up now for developers
 * and admins, and Restore for admins, which replaces every table's rows after a backup of the current ones. A viewer
 * sees the list only.
 */
export function BackupsPage() {
  const project = useGuardedProjectId();
  const role = useRole();
  const canBackUp = hasRole(role, "developer");
  const canRestore = hasRole(role, "admin");
  const projectName = useProject(project).data?.name ?? null;

  const list = useDbBackups(project);
  const backups = useMemo(
    () => list.data?.pages.flatMap((page) => page.data) ?? [],
    [list.data],
  );

  const backUp = useBackUpProject(project);
  const [started, setStarted] = useState<string | null>(null);
  const followed = useDbBackup(project, started);
  const backingUp =
    backUp.isPending ||
    (started !== null && !followed.isError && isOpen(followed.data ?? null));
  const backUpNow = () => {
    backUp.mutate(undefined, {
      onSuccess: (queued) => setStarted(queued.id),
    });
  };

  const [restoring, setRestoring] = useState<DbBackup | null>(null);
  const [restoreId, setRestoreId] = useState<RestoreId | null>(null);
  const restore = useDbRestore(project, restoreId);
  const opener = useRef<HTMLElement | null>(null);

  usePaletteAction(
    "database.backups",
    () => document.getElementById(headingId)?.focus(),
    { enabled: true },
  );

  const backupOutcome =
    started === null || followed.isError
      ? ""
      : backUp.isPending || followed.data === undefined
        ? "Backing up this project's rows…"
        : isOpen(followed.data)
          ? "Backing up this project's rows…"
          : followed.data.status === "succeeded"
            ? `The backup finished: ${formatBytes(followed.data.total_bytes ?? followed.data.database_bytes ?? 0)}.`
            : `The backup failed. ${backupFailureText[followed.data.failure_reason ?? "internal"] ?? backupFailureText.internal}`;
  const restoreOutcome =
    restoreId === null || restoring !== null || restore.isError
      ? ""
      : restore.data === undefined || isOpen(restore.data)
        ? "Restoring the rows…"
        : restore.data.status === "succeeded"
          ? "The restore finished."
          : `The restore failed. ${restoreFailure(restore.data.failure_reason)}`;

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-wrap items-start justify-between gap-4">
        <div className="flex min-w-0 flex-col">
          <Link
            href={databasesHref(project)}
            className="self-start rounded-sm text-caption font-medium text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
          >
            Databases
          </Link>
          <h1
            id={headingId}
            tabIndex={-1}
            className="text-h1 font-medium text-ink outline-none"
          >
            Backups
          </h1>
          <p className="max-w-prose text-body text-ink-muted">
            The backups that hold this project&apos;s rows: the nightly backups
            of the instance and the ones made here. Each holds every database of
            the project. A restore brings back the rows of every table; it
            changes no table, column or file.
          </p>
        </div>
        {canBackUp && (
          <Button type="button" disabled={backingUp} onClick={backUpNow}>
            {backingUp && (
              <Loader2 aria-hidden="true" className="animate-spin" />
            )}
            {backingUp ? "Backing up…" : "Back up now"}
          </Button>
        )}
      </header>
      {!canBackUp && (
        <ReadOnlyNote text="You have read access. Developers and admins back up this project's rows, and only admins restore them." />
      )}
      {backUp.isError && <LoadError error={backUp.error} retry={backUpNow} />}
      {started !== null && followed.isError && (
        <LoadError
          error={followed.error}
          retry={() => void followed.refetch()}
        />
      )}
      {restoreId !== null && restoring === null && restore.isError && (
        <LoadError error={restore.error} retry={() => void restore.refetch()} />
      )}
      <p role="status" className="text-small text-ink empty:hidden">
        {backupOutcome}
        {backupOutcome && restoreOutcome ? " " : ""}
        {restoreOutcome}
      </p>

      {list.isPending ? (
        <TableSkeleton label="Loading the backups" />
      ) : loadFailed(list) ? (
        <LoadError error={list.error} retry={() => void list.refetch()} />
      ) : backups.length === 0 ? (
        <EmptyState icon={DatabaseBackup} title="No backups yet">
          The nightly backup and every backup made here show up once they
          finish.
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Backups">
            <Table>
              <caption className="sr-only">
                Backups that hold this project&apos;s rows, newest first
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Created</TableHead>
                  <TableHead scope="col">Kind</TableHead>
                  <TableHead scope="col">Size</TableHead>
                  <TableHead scope="col">Expires</TableHead>
                  {canRestore && (
                    <TableHead scope="col">
                      <span className="sr-only">Actions</span>
                    </TableHead>
                  )}
                </TableRow>
              </TableHeader>
              <TableBody>
                {backups.map((backup) => (
                  <BackupRow
                    key={backup.id}
                    backup={backup}
                    canRestore={canRestore}
                    ready={projectName !== null}
                    onRestore={(button) => {
                      opener.current = button;
                      setRestoring(backup);
                    }}
                  />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          <LoadMore query={list} />
        </>
      )}

      {canRestore && projectName !== null && (
        <RestoreDialog
          project={project}
          projectName={projectName}
          backup={restoring}
          restoreId={restoreId}
          restore={restore.data ?? null}
          restoreError={restore.error}
          retryRestoreRead={() => void restore.refetch()}
          onStarted={setRestoreId}
          onClose={() => setRestoring(null)}
          onCloseAutoFocus={(event) => {
            if (opener.current?.isConnected) {
              event.preventDefault();
              opener.current.focus();
            } else {
              event.preventDefault();
              document.getElementById(headingId)?.focus();
            }
          }}
        />
      )}
    </div>
  );
}

function BackupRow({
  backup,
  canRestore,
  ready,
  onRestore,
}: {
  backup: DbBackup;
  canRestore: boolean;
  /** The project's name has loaded, so the restore dialog can ask for it. */
  ready: boolean;
  onRestore: (button: HTMLButtonElement) => void;
}) {
  const now = useNow();
  const reason = notRestorableReason(backup, now);
  const reasonId = `${backup.id}-reason`;
  const size = backup.total_bytes ?? backup.database_bytes;
  return (
    <TableRow>
      <TableCell className="whitespace-nowrap text-ink-muted">
        <When value={backup.created_at} />
      </TableCell>
      <TableCell>
        <span className="flex flex-wrap items-center gap-2">
          {dbBackupKindLabels[backup.kind] ?? backup.kind}
          {!backup.schema_matches && (
            <Badge variant="warning" dot>
              Schema changed
            </Badge>
          )}
        </span>
      </TableCell>
      <TableCell className="whitespace-nowrap tabular-nums">
        {size === null ? (
          <span className="text-ink-muted">Instance backup</span>
        ) : (
          formatBytes(size)
        )}
      </TableCell>
      <TableCell className="whitespace-nowrap text-ink-muted">
        <When value={backup.expires_at} fallback="Never" />
      </TableCell>
      {canRestore && (
        <TableCell className="text-right">
          <div className="flex flex-col items-end gap-1">
            <Button
              type="button"
              variant="secondary"
              size="sm"
              disabled={reason !== null || !ready}
              aria-describedby={reason ? reasonId : undefined}
              aria-label={`Restore the rows from the backup of ${whenText(backup.created_at)}…`}
              onClick={(event) => onRestore(event.currentTarget)}
            >
              Restore…
            </Button>
            {reason && (
              <p
                id={reasonId}
                className="max-w-64 text-left text-caption text-ink-muted"
              >
                {reason}
              </p>
            )}
          </div>
        </TableCell>
      )}
    </TableRow>
  );
}
