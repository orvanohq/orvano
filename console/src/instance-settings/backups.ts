import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";

import type { Backup, BackupStatus } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of the backup status and list. */
export const backupsKey = ["backups"] as const;

/** How often an open backup is read again (spec 0092, AC-20). */
export const backupPollMs = 3_000;

/** Whether a run is still open: queued or running. */
export const isOpen = (backup: Pick<Backup, "status"> | null | undefined) =>
  backup?.status === "queued" || backup?.status === "running";

/**
 * `backup.get_status` (spec 0092, AC-9): settings, next run, the open run and the newest success and failure. Read
 * again every 3 seconds while a run is open, so the section follows Back up now to its end.
 */
export function useBackupStatusQuery() {
  return useQuery({
    queryKey: [...backupsKey, "status"],
    queryFn: ({ signal }) => management.backup.getStatus({ signal }),
    retry: false,
    refetchInterval: (query) =>
      isOpen(query.state.data?.running) ? backupPollMs : false,
  });
}

/** `backup.list`: the ten newest instance backups, read again with the status while a run is open. */
export function useBackupListQuery(polling: boolean) {
  return useQuery({
    queryKey: [...backupsKey, "list"],
    queryFn: ({ signal }) => management.backup.list({ limit: 10 }, { signal }),
    retry: false,
    refetchInterval: polling ? backupPollMs : false,
  });
}

/**
 * `backup.create` (AC-9): queues a manual backup, then polls `backup.get` every 3 seconds until it ends, so the
 * section can say how it ended. The status and list read again when it does.
 */
export function useBackUpNow() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: () => management.backup.create(),
    onSuccess: (queued) => {
      client.setQueryData<BackupStatus>([...backupsKey, "status"], (status) =>
        status ? { ...status, running: queued } : status,
      );
      void client.invalidateQueries({ queryKey: backupsKey });
    },
  });
}

/** `backup.get` for the run Back up now started, read every 3 seconds until it ends. */
export function useBackupQuery(id: string | null) {
  return useQuery({
    queryKey: [...backupsKey, "one", id],
    queryFn: ({ signal }) =>
      management.backup.get(id as Backup["id"], { signal }),
    enabled: id !== null,
    retry: false,
    refetchInterval: (query) =>
      query.state.data === undefined || isOpen(query.state.data)
        ? backupPollMs
        : false,
  });
}

/** The words for each backup kind. */
export const backupKindLabels: Record<string, string> = {
  nightly: "Nightly",
  manual: "Manual",
  pre_restore: "Before a restore",
  pre_upgrade: "Before an upgrade",
  project: "Project",
};

/** One sentence for each failure reason (spec 0092, AC-6). */
export const failureText: Record<string, string> = {
  timeout: "It ran longer than the backup timeout.",
  interrupted: "Orvano stopped while it ran.",
  dump_failed: "pg_dump failed. The server logs say why.",
  target_unavailable: "The backup target could not be reached.",
  target_unwritable: "Orvano could not write to the backup target.",
  fence_busy: "Another change held the files too long.",
  out_of_space: "The disk ran out of space.",
  internal: "Something went wrong. The server logs say why.",
};
