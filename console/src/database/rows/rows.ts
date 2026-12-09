"use client";

import { keepPreviousData, useQuery } from "@tanstack/react-query";
import type { Page } from "orvano";

import type {
  ColumnModel,
  DbRow,
  ProjectId,
  Schema,
  TableModel,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

import { databaseKey, findTable, isUniqueColumn, userColumns } from "../schema";

/** Every cached row read of one table (spec 0037, _Data model_); the `"rows"` segment keeps it apart from other keys. */
export function rowsKey(project: string, table: string) {
  return [...databaseKey(project), "rows", table] as const;
}

/** The page sizes of the "Rows per page" select (AC-7). */
export const pageSizes = [25, 50, 100] as const;
export const defaultPageSize = 50;

/** The API's limits on `select` (spec 0032). */
export const maxExpansions = 10;
export const maxSelectLength = 2048;

/** A UUID as the API writes one (lowercase or not). */
export const uuidPattern =
  /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The grid's columns in order (AC-4): `id`, the user columns in schema order, `owner_id`, `created_at`, `updated_at`. */
export function gridColumns(table: TableModel): ColumnModel[] {
  const system = (name: string) =>
    table.columns.filter((c) => c.system && c.name === name);
  return [
    ...system("id"),
    ...userColumns(table),
    ...system("owner_id"),
    ...system("created_at"),
    ...system("updated_at"),
  ];
}

/** How a column's values behave in the grid and the sheet: its type, with the system columns named apart. */
export type ValueKind =
  | "id"
  | "owner_id"
  | "text"
  | "integer"
  | "decimal"
  | "boolean"
  | "datetime"
  | "json"
  | "enum"
  | "file"
  | "relation";

export function kindOf(column: ColumnModel): ValueKind {
  if (column.system) {
    if (column.name === "id") {
      return "id";
    }
    if (column.name === "owner_id") {
      return "owner_id";
    }
    return "datetime";
  }
  switch (column.type) {
    case "integer":
    case "decimal":
    case "boolean":
    case "datetime":
    case "json":
    case "enum":
    case "file":
    case "relation":
      return column.type as ValueKind;
    default:
      return "text";
  }
}

/** The type as a header shows it (AC-4): the Schema tab's name, or `→ <target>` for a relation. */
export function typeLabel(column: ColumnModel): string {
  if (column.type === "relation") {
    return `→ ${column.references ?? ""}`;
  }
  return column.type;
}

/**
 * A target table's display column (AC-6), among its user columns in schema order: the first `text` column holding a
 * single column unique index alone, else the first required `text` column, else the first `text` column, else `id`.
 */
export function displayColumn(table: TableModel | undefined): string {
  if (!table) {
    return "id";
  }
  const texts = userColumns(table).filter((c) => c.type === "text");
  return (
    (
      texts.find((c) => isUniqueColumn(table, c.name)) ??
      texts.find((c) => c.required) ??
      texts[0]
    )?.name ?? "id"
  );
}

/** One keyed expansion of the grid's `select`: the relation column, its key and the target's display column. */
export type Expansion = { column: string; key: string; display: string };

/** The grid's `select` (AC-6) and the expansions it holds, by relation column. */
export type GridSelect = { select: string; expansions: Map<string, Expansion> };

/**
 * `*` plus `<key>:<column>(id,<display>)` per relation column whose target's display column is not `id`, at most 10 in
 * schema order, each key `ref_<column>` cut to 60 characters and made free of the table's columns and the other keys
 * with `_2`, `_3`, …; expansions are dropped from the end until the whole string fits 2,048 characters.
 */
export function gridSelect(schema: Schema, table: TableModel): GridSelect {
  const taken = new Set(table.columns.map((c) => c.name));
  const expansions: Expansion[] = [];
  for (const column of userColumns(table)) {
    if (expansions.length >= maxExpansions) {
      break;
    }
    if (column.type !== "relation") {
      continue;
    }
    const display = displayColumn(findTable(schema, column.references));
    if (display === "id") {
      continue;
    }
    const base = `ref_${column.name}`.slice(0, 60);
    let key = base;
    for (let n = 2; taken.has(key); n++) {
      key = `${base}_${n}`;
    }
    taken.add(key);
    expansions.push({ column: column.name, key, display });
  }
  const part = (e: Expansion) => `${e.key}:${e.column}(id,${e.display})`;
  const build = () => ["*", ...expansions.map(part)].join(",");
  while (build().length > maxSelectLength && expansions.length > 0) {
    expansions.pop();
  }
  return {
    select: build(),
    expansions: new Map(expansions.map((e) => [e.column, e])),
  };
}

/** The display value an expansion answered for a relation cell, or `null` when there is none (AC-6). */
export function relationDisplay(
  row: DbRow,
  expansion: Expansion | undefined,
): string | null {
  if (!expansion) {
    return null;
  }
  const related = row[expansion.key];
  if (related === null || typeof related !== "object") {
    return null;
  }
  const value = (related as Record<string, unknown>)[expansion.display];
  return value === null || value === undefined ? null : String(value);
}

/** The ID of a row as the grid keys it. */
export function rowId(row: DbRow): string {
  return String(row.id);
}

/** A page of rows with its place in the cursor stack (1 is the first page), so a page held on screen keeps its range. */
export type ShownPage = { page: Page<DbRow>; depth: number };

/** One page of rows (AC-4, AC-7): the previous page stays on screen while the next one loads. */
export function useRowsPage(
  project: string,
  table: string,
  query: {
    select: string;
    limit: number;
    filter?: string;
    sort?: string;
    cursor?: string;
    depth: number;
  },
) {
  return useQuery({
    queryKey: [...rowsKey(project, table), "list", query],
    queryFn: async ({ signal }): Promise<ShownPage> => ({
      page: await management.tableRow.list(
        table,
        {
          select: query.select,
          limit: query.limit,
          filter: query.filter || undefined,
          sort: query.sort || undefined,
          cursor: query.cursor,
        },
        { project: project as ProjectId, signal },
      ),
      depth: query.depth,
    }),
    placeholderData: keepPreviousData,
    retry: false,
  });
}

/** The exact count of rows matching the grid's filter (AC-7). */
export function useRowCount(project: string, table: string, filter: string) {
  return useQuery({
    queryKey: [...rowsKey(project, table), "count", filter],
    queryFn: ({ signal }) =>
      management.tableRow.count(
        table,
        { filter: filter || undefined },
        { project: project as ProjectId, signal },
      ),
    staleTime: 30_000,
    retry: false,
  });
}

/** One row for the sheet (AC-10), read with the grid's `select`. */
export function useRow(
  project: string,
  table: string,
  id: string | null,
  select: string,
) {
  return useQuery({
    queryKey: [...rowsKey(project, table), "row", id, select],
    queryFn: ({ signal }) =>
      management.tableRow.get(
        table,
        id ?? "",
        { select },
        { project: project as ProjectId, signal },
      ),
    enabled: id !== null && uuidPattern.test(id),
    retry: false,
  });
}
