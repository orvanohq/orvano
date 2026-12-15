import { useQuery } from "@tanstack/react-query";

import type {
  ColumnModel,
  ProjectId,
  Schema,
  TableModel,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** Every cached Database read of a project starts with this key, so an apply can refresh them all (spec 0034). */
export function databaseKey(project: string) {
  return ["db", project] as const;
}

/** The cache key of the project's schema document. */
export function schemaKey(project: string) {
  return [...databaseKey(project), "schema"] as const;
}

/** Every cached list of the project's migrations (one per status filter). */
export function migrationsKey(project: string) {
  return [...databaseKey(project), "migrations"] as const;
}

/** The cache key of one migration. */
export function migrationKey(project: string, id: string) {
  return [...databaseKey(project), "migration", id] as const;
}

/** The project's schema document (`schema.get`): the one read every Database page shares (spec 0034, Decision). */
export function useSchema(project: string, enabled = true) {
  return useQuery({
    queryKey: schemaKey(project),
    enabled,
    queryFn: ({ signal }): Promise<Schema> =>
      management.schema.get({ project: project as ProjectId, signal }),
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
