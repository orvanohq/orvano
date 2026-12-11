import type { MigrationOperation, TableRulesChange } from "@orvano/management";

import { listWords, ruleActions } from "./rules";

/** The nine column types a person can add (spec 0028, AC-4), in the order the type select shows them. */
export const columnTypes = [
  "text",
  "integer",
  "decimal",
  "boolean",
  "datetime",
  "json",
  "enum",
  "file",
  "relation",
] as const;
export type ColumnTypeName = (typeof columnTypes)[number];

/** `on_delete` of a relation (spec 0028, AC-7). */
export const onDeleteValues = ["restrict", "cascade", "set_null"] as const;
export type OnDeleteValue = (typeof onDeleteValues)[number];

/** Each `on_delete` value in people words. */
export const onDeleteLabels: Record<OnDeleteValue, string> = {
  restrict: "Refuse the delete",
  cascade: "Delete these rows too",
  set_null: "Clear the column",
};

/** `on_row_delete` of a file column (spec 0051, AC-1). */
export const onRowDeleteValues = ["keep", "delete"] as const;
export type OnRowDeleteValue = (typeof onRowDeleteValues)[number];

/** Each `on_row_delete` value in people words. */
export const onRowDeleteLabels: Record<OnRowDeleteValue, string> = {
  keep: "Keep the file",
  delete: "Delete the file too",
};

/** The fields of a new column, as `add_column` takes them. */
export type NewColumn = {
  column: string;
  column_type: ColumnTypeName;
  required: boolean;
  default: unknown;
  unique: boolean;
  values: string[] | null;
  references: string | null;
  on_delete: OnDeleteValue | null;
  bucket: string | null;
  on_row_delete: OnRowDeleteValue | null;
};

/** `add_column` with every field it takes, `null` where unused. */
export function addColumn(table: string, c: NewColumn): MigrationOperation {
  return {
    type: "add_column",
    table,
    column: c.column,
    column_type: c.column_type,
    required: c.required,
    default: c.default ?? null,
    unique: c.unique,
    values: c.column_type === "enum" ? c.values : null,
    references: c.column_type === "relation" ? c.references : null,
    on_delete: c.column_type === "relation" ? c.on_delete : null,
    bucket: c.column_type === "file" ? c.bucket : null,
    on_row_delete: c.column_type === "file" ? c.on_row_delete : null,
  };
}

/** The changed fields of an `alter_column`; a field left out is unchanged. */
export type ColumnChange = {
  required?: boolean;
  default?: unknown;
  drop_default?: true;
  values?: string[];
  on_delete?: OnDeleteValue;
  bucket?: string;
  on_row_delete?: OnRowDeleteValue;
};

/** Whether a change sets anything. */
export function changesAnything(change: ColumnChange): boolean {
  return Object.keys(change).length > 0;
}

export function alterColumn(
  table: string,
  column: string,
  change: ColumnChange,
): MigrationOperation {
  return { type: "alter_column", table, column, ...change };
}

export const createTable = (table: string): MigrationOperation => ({
  type: "create_table",
  table,
});
export const renameTable = (
  table: string,
  newName: string,
): MigrationOperation => ({ type: "rename_table", table, new_name: newName });
export const dropTable = (table: string): MigrationOperation => ({
  type: "drop_table",
  table,
});
export const renameColumn = (
  table: string,
  column: string,
  newName: string,
): MigrationOperation => ({
  type: "rename_column",
  table,
  column,
  new_name: newName,
});
export const dropColumn = (
  table: string,
  column: string,
): MigrationOperation => ({ type: "drop_column", table, column });
export const createIndex = (
  table: string,
  columns: string[],
  unique: boolean,
): MigrationOperation => ({ type: "create_index", table, columns, unique });
export const dropIndex = (
  table: string,
  index: string,
): MigrationOperation => ({ type: "drop_index", table, index });
export const setRules = (
  table: string,
  rules: TableRulesChange,
): MigrationOperation => ({ type: "set_rules", table, rules });

/** The description written for each kind of change (spec 0034, AC-4 to AC-8), cut to the server's 200 characters. */
export const describe = {
  addColumn: (table: string, column: string) =>
    cap(`Add column ${table}.${column}`),
  changeColumn: (table: string, column: string) =>
    cap(`Change column ${table}.${column}`),
  dropColumn: (table: string, column: string) =>
    cap(`Drop column ${table}.${column}`),
  createTable: (table: string) => cap(`Create table ${table}`),
  renameTable: (table: string, newName: string) =>
    cap(`Rename table ${table} to ${newName}`),
  dropTable: (table: string) => cap(`Drop table ${table}`),
  addIndex: (table: string, columns: readonly string[]) =>
    cap(`Add index on ${table} (${columns.join(", ")})`),
  dropIndex: (index: string) => cap(`Drop index ${index}`),
  setRules: (table: string) => cap(`Set rules on ${table}`),
};

function cap(text: string): string {
  return text.length <= 200 ? text : `${text.slice(0, 199)}…`;
}

/** One operation as a change line (spec 0034, *Change lines*): its sign, the word for screen readers, and its text. */
export type ChangeLine = {
  sign: "+" | "~" | "−" | "•";
  word: "Add" | "Change" | "Remove" | "Other";
  text: string;
};

/** A default as the change lines and tables show it (spec 0034, *Defaults*). */
export function defaultWords(value: unknown, type?: string): string {
  if (value === null || value === undefined) {
    return "None";
  }
  if (value === "now" && type === "datetime") {
    return "Now";
  }
  if (typeof value === "string") {
    return type === "decimal" || type === "enum" || type === "datetime"
      ? value
      : JSON.stringify(value);
  }
  return JSON.stringify(value);
}

function columnDetails(op: MigrationOperation): string {
  const parts: string[] = [op.column_type ?? "column"];
  parts.push(op.required ? "required" : "optional");
  if (op.default !== null && op.default !== undefined) {
    parts.push(`default ${defaultWords(op.default, op.column_type ?? "")}`);
  }
  if (op.unique) {
    parts.push("unique");
  }
  if (op.values) {
    parts.push(`values ${op.values.join(", ")}`);
  }
  if (op.references) {
    parts.push(
      `→ ${op.references}, on delete ${(op.on_delete ?? "restrict").replace("_", " ")}`,
    );
  }
  if (op.bucket) {
    parts.push(fileWords(op.bucket, op.on_row_delete));
  }
  return parts.join(", ");
}

/** A file column's bucket and row delete action in a change line. */
function fileWords(bucket: string, onRowDelete: string | null | undefined) {
  return `in bucket ${bucket}, on row delete ${onRowDelete ?? "keep"} the file`;
}

function alterDetails(op: MigrationOperation): string {
  const parts: string[] = [];
  if (op.required !== null && op.required !== undefined) {
    parts.push(op.required ? "required" : "optional");
  }
  if (op.drop_default) {
    parts.push("no default");
  } else if (op.default !== null && op.default !== undefined) {
    parts.push(`default ${defaultWords(op.default)}`);
  }
  if (op.values) {
    parts.push(`values ${op.values.join(", ")}`);
  }
  if (op.on_delete) {
    parts.push(`on delete ${op.on_delete.replace("_", " ")}`);
  }
  if (op.bucket) {
    parts.push(`bucket ${op.bucket}`);
  }
  if (op.on_row_delete) {
    parts.push(`on row delete ${op.on_row_delete} the file`);
  }
  return parts.join(", ");
}

/** Each operation as one line (spec 0034, *Change lines*); a type this console does not know still shows. */
export function changeLine(op: MigrationOperation): ChangeLine {
  const t = op.table ?? "";
  switch (op.type) {
    case "create_table":
      return { sign: "+", word: "Add", text: `Add table ${t}` };
    case "rename_table":
      return {
        sign: "~",
        word: "Change",
        text: `Rename table ${t} to ${op.new_name ?? ""}`,
      };
    case "drop_table":
      return { sign: "−", word: "Remove", text: `Drop table ${t}` };
    case "add_column":
      return {
        sign: "+",
        word: "Add",
        text: `Add column ${t}.${op.column ?? ""}: ${columnDetails(op)}`,
      };
    case "rename_column":
      return {
        sign: "~",
        word: "Change",
        text: `Rename column ${t}.${op.column ?? ""} to ${op.new_name ?? ""}`,
      };
    case "alter_column":
      return {
        sign: "~",
        word: "Change",
        text: `Change column ${t}.${op.column ?? ""}: ${alterDetails(op)}`,
      };
    case "drop_column":
      return {
        sign: "−",
        word: "Remove",
        text: `Drop column ${t}.${op.column ?? ""}`,
      };
    case "create_index":
      return {
        sign: "+",
        word: "Add",
        text: `Add index on ${t} (${(op.columns ?? []).join(", ")})${op.unique ? ", unique" : ""}`,
      };
    case "drop_index":
      return {
        sign: "−",
        word: "Remove",
        text: `Drop index ${op.index ?? ""}`,
      };
    case "set_rules": {
      const rules = op.rules ?? {};
      const parts = ruleActions
        .filter((a) => rules[a] !== null && rules[a] !== undefined)
        .map((a) => `${a} ${listWords(rules[a] ?? [])}`);
      return {
        sign: "~",
        word: "Change",
        text: `Set rules on ${t}: ${parts.join("; ")}`,
      };
    }
    default:
      return {
        sign: "•",
        word: "Other",
        text: t ? `${op.type} on ${t}` : op.type,
      };
  }
}
