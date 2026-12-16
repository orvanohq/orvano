import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import type { Migration, MigrationId, ProjectId } from "@orvano/management";

import type { BadgeVariant } from "@/components/ui/badge";
import { management } from "@/lib/api/transport";

import { migrationKey, migrationsKey } from "../schema";

/** The status filters of the Migrations page (spec 0034, AC-14); `all` sends no `status`. */
export const statusFilters = ["all", "planned", "applied", "expired"] as const;
export type StatusFilter = (typeof statusFilters)[number];

/** Each filter's name for people. */
export const statusFilterLabels: Record<StatusFilter, string> = {
  all: "All",
  planned: "Planned",
  applied: "Applied",
  expired: "Expired",
};

/** The address's `status` as a filter: an unknown value reads as All. */
export function parseStatus(value: string | null): StatusFilter {
  return (statusFilters as readonly string[]).includes(value ?? "")
    ? (value as StatusFilter)
    : "all";
}

/** A well formed migration ID (`mig_` and a 26 character ULID, spec 0005). */
export const migrationIdPattern = /^mig_[0-7][0-9a-hjkmnp-tv-z]{25}$/;

/** The page size of the Migrations list. */
export const migrationPageSize = 25;

/** `migration.list` of one database newest first, 25 a page, for one status filter (AC-14). */
export function useMigrations(
  project: string,
  database: string,
  status: StatusFilter,
) {
  return useInfiniteQuery({
    queryKey: [...migrationsKey(project, database), status] as const,
    queryFn: ({ pageParam, signal }) =>
      management.migration.list(
        database,
        {
          limit: migrationPageSize,
          ...(status === "all" ? {} : { status }),
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** One migration (`migration.get`) for the sheet, read only when the list has not loaded it. */
export function useMigration(
  project: string,
  database: string,
  id: string | null,
  enabled: boolean,
) {
  return useQuery({
    queryKey: migrationKey(project, database, id ?? ""),
    queryFn: ({ signal }) =>
      management.migration.get(database, id as MigrationId, {
        signal,
        project: project as ProjectId,
      }),
    enabled: enabled && id !== null,
    retry: false,
  });
}

/** Whether a migration can still be applied: planned, neither stale nor expired. */
export function isOpenPlan(migration: Migration): boolean {
  return migration.status === "planned" && !migration.stale;
}

/** Whether a migration is a plan that can no longer be applied as it is. */
export function isDeadPlan(migration: Migration): boolean {
  return (
    migration.status === "expired" ||
    (migration.status === "planned" && migration.stale)
  );
}

/** Whether Plan again may replay a migration's stored operations (AC-15): never over `set_rules`. */
export function canReplan(migration: Migration): boolean {
  return !migration.operations.some((op) => op.type === "set_rules");
}

/** A migration's status as a text badge (AC-14): Stale for a planned one with `stale`; an unknown status as itself. */
export function statusBadge(migration: Migration): {
  label: string;
  variant: BadgeVariant;
} {
  switch (migration.status) {
    case "applied":
      return { label: "Applied", variant: "success" };
    case "planned":
      return migration.stale
        ? { label: "Stale", variant: "warning" }
        : { label: "Planned", variant: "brand" };
    case "expired":
      return { label: "Expired", variant: "neutral" };
    default:
      return { label: migration.status, variant: "neutral" };
  }
}
