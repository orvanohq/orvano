import { useRef, useState } from "react";

import type { Backup, BackupStatus } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { CopyBlock, copyOutcomeText } from "@/components/copy-block";
import { LoadError } from "@/components/states/load-error";
import { Loading, TableSkeleton } from "@/components/states/loading";
import { StatusDot, type Status } from "@/components/status-dot";
import { StatusRegion, useAnnounce } from "@/components/status-region";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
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
import { whenText } from "@/lib/time";
import { usePaletteAction } from "@/palette/intent";
import { SettingsSection } from "@/project-settings/settings-section";
import { formatBytes } from "@/storage/sizes";

import {
  backupKindLabels,
  failureText,
  isOpen,
  useBackUpNow,
  useBackupListQuery,
  useBackupQuery,
  useBackupStatusQuery,
} from "./backups";

const titleId = "backups-title";

/**
 * Instance settings, Backups (`#backups`, spec 0092, AC-20): the nightly backup's settings and its newest runs, Back
 * up now, and for each backup that succeeded the command that restores the instance from it. The console never
 * restores the instance itself: a restore stops Orvano, so it runs on the server.
 */
export function BackupsSection() {
  return (
    <StatusRegion>
      <BackupsContent />
    </StatusRegion>
  );
}

function BackupsContent() {
  const isAdmin = hasRole(useRole(), "admin");
  const section = useRef<HTMLElement>(null);
  const status = useBackupStatusQuery();
  const running = isOpen(status.data?.running);
  const list = useBackupListQuery(running);
  const backUp = useBackUpNow();
  const [started, setStarted] = useState<string | null>(null);
  const followed = useBackupQuery(started);
  const announce = useAnnounce();

  const canBackUp =
    isAdmin && status.data?.enabled === true && !running && !backUp.isPending;
  const backUpNow = () => {
    backUp.mutate(undefined, {
      onSuccess: (queued) => {
        setStarted(queued.id);
        announce?.("Backup started.");
      },
    });
  };
  usePaletteAction("backups.back_up_now", backUpNow, {
    enabled: canBackUp,
    ready: status.isSuccess,
  });
  usePaletteAction(
    "backups.open",
    () => {
      section.current?.scrollIntoView({ block: "start" });
      section.current?.focus({ preventScroll: true });
    },
    { enabled: isAdmin },
  );

  const outcome =
    followed.data && !isOpen(followed.data) ? followed.data : null;

  return (
    <div id="backups" className="scroll-mt-16">
      <SettingsSection
        sectionRef={section}
        id={titleId}
        title="Backups"
        description="Each night Orvano backs up its database and every project's files, encrypted with a key made from the master key. A backup holds every project, so only admins see it."
        actions={
          <Button
            type="button"
            data-palette-opener="backups.back_up_now"
            disabled={!canBackUp}
            onClick={backUpNow}
          >
            {running || backUp.isPending ? "Backing up…" : "Back up now"}
          </Button>
        }
      >
        {status.isPending ? (
          <Loading thing="the backup status" />
        ) : status.isError ? (
          <LoadError error={status.error} retry={() => void status.refetch()} />
        ) : (
          <StatusFacts status={status.data} />
        )}
        {backUp.isError && <LoadError error={backUp.error} retry={backUpNow} />}
        <p role="status" className="text-small text-ink-muted empty:hidden">
          {outcome
            ? outcome.status === "succeeded"
              ? `The backup finished: ${formatBytes(outcome.total_bytes ?? 0)}.`
              : `The backup failed. ${failureText[outcome.failure_reason ?? "internal"] ?? failureText.internal}`
            : ""}
        </p>
        <BackupList query={list} />
      </SettingsSection>
    </div>
  );
}

function StatusFacts({ status }: { status: BackupStatus }) {
  if (!status.enabled) {
    return (
      <p className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
        Backups are off on this server (<code>ORVANO_BACKUPS_ENABLED</code> is
        false in its <code>.env</code>), so nothing is backed up. Set it to{" "}
        <code>true</code> and restart Orvano to turn them back on.
      </p>
    );
  }
  const last = status.last_succeeded;
  const failed = status.last_failed;
  const failedLast =
    failed !== null && (last === null || failed.created_at > last.created_at);
  return (
    <dl className="grid grid-cols-1 gap-x-6 gap-y-3 text-body sm:grid-cols-[auto_1fr]">
      <dt className="text-ink-muted">Schedule</dt>
      <dd className="text-ink">
        <code className="font-mono text-mono-small">{status.schedule}</code> (
        {status.time_zone})
        {status.next_run_at && (
          <>
            , next <When value={status.next_run_at} />
          </>
        )}
      </dd>
      <dt className="text-ink-muted">Kept in</dt>
      <dd className="font-mono text-mono-small break-all text-ink">
        {status.location}
      </dd>
      <dt className="text-ink-muted">Kept for</dt>
      <dd className="text-ink">
        {status.retention_days === 1
          ? "1 day"
          : `${status.retention_days} days`}
      </dd>
      <dt className="text-ink-muted">Last backup</dt>
      <dd className="text-ink">
        {last ? (
          <>
            <When value={last.finished_at ?? last.created_at} />,{" "}
            {formatBytes(last.total_bytes ?? 0)}
          </>
        ) : (
          "None yet"
        )}
      </dd>
      {failedLast && failed && (
        <>
          <dt className="text-ink-muted">Last failure</dt>
          <dd className="text-ink">
            <When value={failed.finished_at ?? failed.created_at} />:{" "}
            {failureText[failed.failure_reason ?? "internal"] ??
              failureText.internal}
          </dd>
        </>
      )}
      {status.target === "local" && (
        <dd className="text-small text-ink-muted sm:col-span-2">
          Backups stay on this server&apos;s disk. Copy them off the server, or
          use S3, so a lost disk does not take them too.
        </dd>
      )}
    </dl>
  );
}

const statusOf: Record<string, [Status, string]> = {
  queued: ["warning", "Queued"],
  running: ["warning", "Running"],
  succeeded: ["success", "Succeeded"],
  failed: ["danger", "Failed"],
};

function BackupList({
  query,
}: {
  query: ReturnType<typeof useBackupListQuery>;
}) {
  const [restoring, setRestoring] = useState<Backup | null>(null);
  const opener = useRef<HTMLButtonElement | null>(null);
  const announce = useAnnounce();

  if (query.isPending) {
    return <TableSkeleton label="Loading backups" />;
  }
  if (query.isError) {
    return <LoadError error={query.error} retry={() => void query.refetch()} />;
  }
  const rows = query.data.data;
  if (rows.length === 0) {
    return <p className="text-body text-ink-muted">No backups yet.</p>;
  }
  return (
    <>
      <TableScroll label="Backup list">
        <Table>
          <caption className="sr-only">The ten newest backups</caption>
          <TableHeader>
            <TableRow className="hover:bg-transparent">
              <TableHead scope="col">Created</TableHead>
              <TableHead scope="col">Kind</TableHead>
              <TableHead scope="col">Status</TableHead>
              <TableHead scope="col">Size</TableHead>
              <TableHead scope="col">Expires</TableHead>
              <TableHead scope="col">
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {rows.map((backup) => {
              const [dot, word] = statusOf[backup.status] ?? [
                "warning",
                backup.status,
              ];
              return (
                <TableRow key={backup.id}>
                  <TableCell className="whitespace-nowrap text-ink-muted">
                    <When value={backup.created_at} />
                  </TableCell>
                  <TableCell>
                    {backupKindLabels[backup.kind] ?? backup.kind}
                  </TableCell>
                  <TableCell>
                    <StatusDot status={dot}>{word}</StatusDot>
                  </TableCell>
                  <TableCell className="tabular-nums">
                    {backup.total_bytes === null
                      ? "—"
                      : formatBytes(backup.total_bytes)}
                  </TableCell>
                  <TableCell className="whitespace-nowrap text-ink-muted">
                    <When value={backup.expires_at} fallback="—" />
                  </TableCell>
                  <TableCell className="text-right">
                    {backup.restore_command && (
                      <Button
                        type="button"
                        variant="secondary"
                        size="sm"
                        aria-label={`Restore from the backup of ${whenText(backup.created_at)}…`}
                        onClick={(event) => {
                          opener.current = event.currentTarget;
                          setRestoring(backup);
                        }}
                      >
                        Restore…
                      </Button>
                    )}
                  </TableCell>
                </TableRow>
              );
            })}
          </TableBody>
        </Table>
      </TableScroll>
      <Dialog
        open={restoring !== null}
        onOpenChange={(open) => !open && setRestoring(null)}
      >
        <DialogContent
          size="lg"
          onCloseAutoFocus={(event) => {
            if (opener.current?.isConnected) {
              event.preventDefault();
              opener.current.focus();
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>Restore the instance</DialogTitle>
            <DialogDescription>
              Run this on the server. It stops Orvano while it runs, takes a
              safety backup of the instance as it is now, then brings back the
              database and every project&apos;s files as they were in this
              backup.
            </DialogDescription>
          </DialogHeader>
          {restoring?.restore_command && (
            <CopyBlock
              text={restoring.restore_command}
              label="Restore command"
              onCopied={(outcome) => announce?.(copyOutcomeText[outcome])}
            />
          )}
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              onClick={() => setRestoring(null)}
            >
              Close
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </>
  );
}
