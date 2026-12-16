import { useQuery } from "@tanstack/react-query";

import type { ProjectId, SchemaStats } from "@orvano/management";

import { management } from "@/lib/api/transport";

import { databaseKey } from "./schema";

/** The cache key of one database's estimated row counts (spec 0037, _Data model_). */
export function statsKey(project: string, database: string) {
  return [...databaseKey(project, database), "stats"] as const;
}

/**
 * Every table's estimated row count (`schema.stats`, spec 0037 AC-2). A failure shows no counts and nothing else, so it
 * is not retried; the numbers are estimates, so they stay fresh for 30 seconds.
 */
export function useTableStats(project: string, database: string) {
  return useQuery({
    queryKey: statsKey(project, database),
    queryFn: ({ signal }): Promise<SchemaStats> =>
      management.schema.stats(database, {
        project: project as ProjectId,
        signal,
      }),
    staleTime: 30_000,
    retry: false,
  });
}

/** The estimates by table name, or `undefined` while they load or when they failed. */
export function estimatesOf(
  stats: SchemaStats | undefined,
): Map<string, number> | undefined {
  return stats
    ? new Map(stats.tables.map((t) => [t.name, t.row_estimate]))
    : undefined;
}

const digits = new Intl.NumberFormat("en");
const compact = new Intl.NumberFormat("en", { notation: "compact" });

/** A count in full digits with separators: "12,345". */
export function formatCount(n: number): string {
  return digits.format(n);
}

/** An estimate as the panel shows it: digits below 10,000 ("8,931"), compact from there ("12K", "3.4M"). */
export function formatEstimate(n: number): string {
  return n < 10_000 ? digits.format(n) : compact.format(n);
}
