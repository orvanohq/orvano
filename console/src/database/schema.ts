import { useQuery } from "@tanstack/react-query";

import type {
  ColumnModel,
  ProjectId,
  Schema,
  TableModel,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/**
 * Every cached Database read of a project starts with this key (spec 0034): a restore or an approval, which may touch
 * any database, refreshes them all. Project wide reads under it use a name no database can have (spec 0094, AC-2):
 * `databases`, `backups` and `orvano_buckets`.
 */
export function dbProjectKey(project: string) {
  return ["db", project] as const;
}

/**
 * Every cached read of one database starts with this key (spec 0094, AC-26), so two databases never share a cache
 * entry and an apply in one refreshes only that database's reads.
 */
export function databaseKey(project: string, database: string) {
  return [...dbProjectKey(project), database] as const;
}

/** The cache key of one database's schema document. */
export function schemaKey(project: string, database: string) {
  return [...databaseKey(project, database), "schema"] as const;
}

/** Every cached list of one database's migrations (one per status filter). */
export function migrationsKey(project: string, database: string) {
  return [...databaseKey(project, database), "migrations"] as const;
}

/** The cache key of one migration. */
export function migrationKey(project: string, database: string, id: string) {
  return [...databaseKey(project, database), "migration", id] as const;
}

/** One database's schema document (`schema.get`): the one read every Database page shares (spec 0034, Decision). */
export function useSchema(project: string, database: string, enabled = true) {
  return useQuery({
    queryKey: schemaKey(project, database),
    enabled,
    queryFn: ({ signal }): Promise<Schema> =>
      management.schema.get(database, {
        project: project as ProjectId,
        signal,
      }),
    retry: false,
  });
}

/** One table of the schema by name, or `undefined` when the schema has none by that name. */
export function findTable(
  schema: Schema | undefined,
  name: string | null,
): TableModel | undefined {
  return name ? schema?.tables.find((t) => t.name === name) : undefined;
}

/** The columns a person added, without the four system ones. */
export function userColumns(table: TableModel): ColumnModel[] {
  return table.columns.filter((c) => !c.system);
}

/** Whether a single column unique index holds exactly this column (AC-3, "Unique"). */
export function isUniqueColumn(table: TableModel, column: string): boolean {
  return table.indexes.some(
    (i) => i.unique && i.columns.length === 1 && i.columns[0] === column,
  );
}

/** The number of table rules lists that are not empty. */
export function hasRules(table: TableModel): boolean {
  const { read, create, update, delete: remove } = table.rules;
  return read.length + create.length + update.length + remove.length > 0;
}
