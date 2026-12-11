// The shape of a generated `Database` type (spec 0036, AC-4) and the table views the builder reads it through.

import type { FilterValue } from "./encode.ts";

/** A column's kind as `orvano types` writes it in `columns`. */
export type ColumnKind =
  | "text"
  | "integer"
  | "decimal"
  | "boolean"
  | "datetime"
  | "json"
  | "enum"
  | "file"
  | "relation"
  | "id"
  | "owner_id";

/**
 * A file column's value as a row answers it (spec 0051): the file's `fil_` ID, a link that works with no credential
 * (a signed link until `expires_at`, or a public bucket's plain link with `expires_at: null`), or `url: null` when the
 * file is gone or the reader may not read it. Write the column back with `id`.
 */
export type OrvanoFileLink = {
  id: string;
  url: string | null;
  expires_at: string | null;
};

/** One table of a generated `Database`. */
export type GenericTable = {
  row: Record<string, unknown>;
  insert: Record<string, unknown>;
  update: Record<string, unknown>;
  columns: Record<string, ColumnKind>;
  relations: Record<string, string>;
};

/** What `createClient<Database>` accepts: the `Database` type of an `orvano-types.ts` file (format 1). */
export type GenericDatabase = { tables: Record<string, GenericTable> };

/** The database of a client given no `Database` type: any table, any column, rows as `DbRow`. */
export type AnyDatabase = { tables: Record<string, GenericTable> };

/**
 * How a builder sees its table: `typed` from a generated `Database`, `row` from `from<Post>(...)` (column names checked,
 * values loose), `loose` with no types at all.
 */
export type QueryTable = {
  mode: "typed" | "row" | "loose";
  row: Record<string, unknown>;
  insert: Record<string, unknown>;
  update: Record<string, unknown>;
  columns: Record<string, ColumnKind>;
  /** The row type of each relation column's target table. */
  targets: Record<string, Record<string, unknown>>;
};

type TargetRow<D extends GenericDatabase, T> = T extends keyof D["tables"]
  ? D["tables"][T]["row"]
  : never;

/** The view of table `K` of `D`. */
export type TableOf<D extends GenericDatabase, K extends keyof D["tables"]> = {
  mode: string extends keyof D["tables"] ? "loose" : "typed";
  row: D["tables"][K]["row"];
  insert: D["tables"][K]["insert"];
  update: D["tables"][K]["update"];
  columns: D["tables"][K]["columns"];
  targets: {
    [C in keyof D["tables"][K]["relations"]]: TargetRow<
      D,
      D["tables"][K]["relations"][C]
    >;
  };
};

/** The view of a table read as `R` (`from<Post>('posts')`). */
export type RowTable<R extends Record<string, unknown>> = {
  mode: "row";
  row: R;
  insert: Partial<R>;
  update: Partial<R>;
  columns: Record<keyof R & string, ColumnKind>;
  targets: Record<string, never>;
};

type ColumnsOfKind<
  T extends QueryTable,
  Allowed extends ColumnKind,
> = T["mode"] extends "typed"
  ? {
      [C in keyof T["columns"] & string]: T["columns"][C] extends Allowed
        ? C
        : never;
    }[keyof T["columns"] & string]
  : T["mode"] extends "row"
    ? keyof T["row"] & string
    : string;

/** Columns `eq`, `neq` and `in` take: every kind but `json`. */
export type EqColumn<T extends QueryTable> = ColumnsOfKind<
  T,
  Exclude<ColumnKind, "json">
>;

/** Columns `gt`, `gte`, `lt` and `lte` take: every kind but `boolean`, `json`, `owner_id` and `file`. */
export type CompareColumn<T extends QueryTable> = ColumnsOfKind<
  T,
  Exclude<ColumnKind, "boolean" | "json" | "owner_id" | "file">
>;

/** Columns `contains` takes: `text` only. */
export type TextColumn<T extends QueryTable> = ColumnsOfKind<T, "text">;

/** Every column: `isNull` takes any. */
export type AnyColumn<T extends QueryTable> = ColumnsOfKind<T, ColumnKind>;

/** Columns `order` takes: every kind but `json`. */
export type SortColumn<T extends QueryTable> = EqColumn<T>;

type KindValue<K, V> = K extends "enum"
  ? NonNullable<V>
  : K extends "integer"
    ? number | bigint
    : K extends "boolean"
      ? boolean
      : K extends "datetime"
        ? string | Date
        : string;

/** The value a filter on column `C` takes: by its kind when typed, else any filter value. */
export type ValueOf<
  T extends QueryTable,
  C extends string,
> = T["mode"] extends "typed"
  ? C extends keyof T["columns"]
    ? KindValue<T["columns"][C], T["row"][C]>
    : never
  : FilterValue;
