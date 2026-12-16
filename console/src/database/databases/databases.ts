import { useQuery } from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";

import type { DatabaseInfo, ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

import { dbProjectKey } from "../schema";

/**
 * The cache key of the project's database list (spec 0094, AC-26), under the project's Database key so a restore or
 * an approval reads it again; `databases` is a name no database can have (AC-2).
 */
export function databasesKey(project: string) {
  return [...dbProjectKey(project), "databases"] as const;
}

/**
 * Every database of the project (`project_database.list`, page after page): `default` first, then by name (AC-6). A
 * project holds at most a few dozen (AC-4), so the page and the switcher read them all at once.
 */
export function useDatabases(project: string, enabled = true) {
  return useQuery({
    queryKey: databasesKey(project),
    enabled: enabled && project !== "",
    queryFn: async ({ signal }): Promise<DatabaseInfo[]> => {
      const list: DatabaseInfo[] = [];
      for await (const database of management.projectDatabase.listAll(
        { limit: 100 },
        { project: project as ProjectId, signal },
      )) {
        list.push(database);
      }
      return list;
    },
    staleTime: 30_000,
    retry: false,
  });
}

/** `project_database.create` (AC-5): the type is always `postgres`, the only one there is. */
export function createDatabase(project: string, name: string) {
  return management.projectDatabase.create(
    { name, type: "postgres" },
    { project: project as ProjectId },
  );
}

/** `project_database.delete` (AC-7): `confirm` repeats the name. */
export function deleteDatabase(project: string, name: string) {
  return management.projectDatabase.delete(
    name,
    { confirm: name },
    { project: project as ProjectId },
  );
}

/** Whether a failure says the database is gone (`db.database_not_found`, spec 0094 AC-11). */
export function isDatabaseNotFound(error: unknown): boolean {
  return (
    error instanceof OrvanoApiError && error.code === "db.database_not_found"
  );
}

/** A database's type in words: `postgres` reads as Postgres; a type this console does not know reads as itself. */
export function typeLabel(type: string): string {
  return type === "postgres" ? "Postgres" : type;
}
