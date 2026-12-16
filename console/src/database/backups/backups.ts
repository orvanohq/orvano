import {
  useInfiniteQuery,
  useMutation,
  useQuery,
  useQueryClient,
} from "@tanstack/react-query";

import type {
  BackupId,
  DbBackup,
  DbRestore,
  ProjectId,
  RestoreId,
} from "@orvano/management";

import { backupPollMs, isOpen } from "@/instance-settings/backups";
import { management } from "@/lib/api/transport";

import { dbProjectKey } from "../schema";

export { backupPollMs, isOpen };

/**
 * The cache key of the project's backups and restores, under the project's Database key so a restore reads both again;
 * `backups` is a name no database can have (spec 0094, AC-2).
 */
export function dbBackupsKey(project: string) {
  return [...dbProjectKey(project), "backups"] as const;
}

/** The page size of the backup list. */
export const backupPageSize = 25;

/** `db_backup.list` (spec 0092, AC-10): the backups that hold this project, newest first, 25 a page. */
export function useDbBackups(project: string) {
  return useInfiniteQuery({
    queryKey: [...dbBackupsKey(project), "list"] as const,
    queryFn: ({ pageParam, signal }) =>
      management.dbBackup.list(
        { limit: backupPageSize, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `db_backup.create` (AC-10): queues a project backup; the page follows it with `useDbBackup`. */
export function useBackUpProject(project: string) {
  return useMutation({
    mutationFn: () =>
      management.dbBackup.create({ project: project as ProjectId }),
  });
}

/**
 * `db_backup.get` for the backup Back up now started, read every 3 seconds until it ends. The list reads again when
 * it does, since it holds only backups that succeeded.
 */
export function useDbBackup(project: string, id: string | null) {
  const client = useQueryClient();
  return useQuery({
    queryKey: [...dbBackupsKey(project), "one", id],
    queryFn: async ({ signal }) => {
      const backup = await management.dbBackup.get(id as BackupId, {
        signal,
        project: project as ProjectId,
      });
      if (!isOpen(backup)) {
        void client.invalidateQueries({
          queryKey: [...dbBackupsKey(project), "list"],
        });
      }
      return backup;
    },
    enabled: id !== null,
    retry: false,
    refetchInterval: (query) =>
      query.state.data === undefined || isOpen(query.state.data)
        ? backupPollMs
        : false,
  });
}

/**
 * The dry run of `db_backup.restore` (AC-11): the tables whose rows would be replaced, and the refusals (schema
 * changed, a backup or restore running, the key missing) before anything is asked. It stores nothing, so it is
 * never cached.
 */
export function useRestorePreview(project: string, backup: BackupId | null) {
  return useQuery({
    queryKey: [...dbBackupsKey(project), "preview", backup],
    queryFn: async ({ signal }) => {
      const answer = await management.dbBackup.dryRun.restore(
        backup as BackupId,
        { signal, project: project as ProjectId },
      );
      return answer.result.replaced_tables ?? [];
    },
    enabled: backup !== null,
    retry: false,
    gcTime: 0,
    staleTime: 0,
    refetchOnWindowFocus: false,
  });
}

/** `db_backup.restore` (AC-11): queues the restore. */
export function useRestoreBackup(project: string) {
  return useMutation({
    mutationFn: (backup: BackupId) =>
      management.dbBackup.restore(backup, { project: project as ProjectId }),
  });
}

/**
 * `db_restore.get` (AC-11) for the restore just asked for, read every 3 seconds until it ends. When it ends every
 * Database read of the project goes stale: the rows, the estimates and the backups (the safety backup is new).
 */
export function useDbRestore(project: string, id: RestoreId | null) {
  const client = useQueryClient();
  return useQuery({
    queryKey: [...dbBackupsKey(project), "restore", id],
    queryFn: async ({ signal }): Promise<DbRestore> => {
      const restore = await management.dbRestore.get(id as RestoreId, {
        signal,
        project: project as ProjectId,
      });
      if (!isOpen(restore)) {
        void client.invalidateQueries({
          queryKey: dbProjectKey(project),
          predicate: (query) => query.queryKey[2] !== "backups",
        });
        void client.invalidateQueries({
          queryKey: [...dbBackupsKey(project), "list"],
        });
      }
      return restore;
    },
    enabled: id !== null,
    retry: false,
    refetchInterval: (query) =>
      query.state.data === undefined || isOpen(query.state.data)
        ? backupPollMs
        : false,
  });
}

/** The words for each kind of backup that holds a project's rows. */
export const dbBackupKindLabels: Record<string, string> = {
  nightly: "Nightly",
  manual: "Manual",
  pre_restore: "Before a restore",
  pre_upgrade: "Before an upgrade",
  project: "Project",
};

/** Whether a backup is one of the instance's own, whose part for one project has no size of its own (AC-10). */
export const isInstanceBackup = (backup: Pick<DbBackup, "kind">) =>
  backup.kind === "nightly" ||
  backup.kind === "manual" ||
  backup.kind === "pre_upgrade";

/** Why a backup cannot be restored, in one sentence, or null when it can (`restorable`, AC-10). */
export function notRestorableReason(
  backup: Pick<DbBackup, "restorable" | "schema_matches" | "expires_at">,
  now: number,
): string | null {
  if (backup.restorable) {
    return null;
  }
  if (!backup.schema_matches) {
    return "Your tables changed since this backup, so its rows no longer fit them.";
  }
  if (backup.expires_at !== null && Date.parse(backup.expires_at) <= now) {
    return "This backup has expired.";
  }
  return "This backup cannot be restored on this server.";
}

/** One sentence for each reason a restore fails (spec 0092, AC-13). */
export const restoreFailureText: Record<string, string> = {
  schema_changed:
    "Your tables changed after the restore was asked for, so nothing was replaced.",
  load_failed:
    "The backup's rows did not fit your tables, so the restore rolled back and your rows are as they were.",
  key_missing:
    "This server no longer has the key the backup was encrypted with, so nothing was replaced.",
  download_failed:
    "Orvano could not read the backup from where it is kept, so nothing was replaced.",
  safety_backup_failed:
    "Orvano could not back up your current rows first, so nothing was replaced.",
  privileges:
    "The database login may not load rows this way, so nothing was replaced. The restore docs name the grant it needs.",
  out_of_space:
    "The server ran out of disk space to unpack the backup, so nothing was replaced.",
  timeout:
    "It ran too long, or your tables stayed busy with open writes, so it rolled back and your rows are as they were. Try again later.",
  interrupted:
    "Orvano stopped while it ran. The load rolled back, so your rows are as they were.",
  internal:
    "Something went wrong and the restore rolled back. The server logs say why.",
};

/** The sentence for a restore's failure. */
export const restoreFailure = (reason: string | null) =>
  restoreFailureText[reason ?? "internal"] ?? restoreFailureText.internal;

/** One sentence for each reason a project backup fails (AC-6). */
export { failureText as backupFailureText } from "@/instance-settings/backups";
