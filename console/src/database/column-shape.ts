import { z } from "zod";

import {
  columnTypes,
  onDeleteValues,
  type ColumnTypeName,
  onRowDeleteValues,
  type NewColumn,
  type OnDeleteValue,
  type OnRowDeleteValue,
} from "./operations";

/** Table and column names (spec 0028, AC-10): a lowercase letter, then up to 62 lowercase letters, digits or `_`. */
export const namePattern = /^[a-z][a-z0-9_]{0,62}$/;
export const nameRule =
  "Use a lowercase letter, then up to 62 lowercase letters, digits or _.";

/** Table names the `/v1/db/{database}/...` routes keep (spec 0028, *Operations*). */
export const reservedTableNames = [
  "tables",
  "migrations",
  "schema",
  "transactions",
  "types",
] as const;

/** Column names every table already has (spec 0028). */
export const systemColumnNames = [
  "id",
  "created_at",
  "updated_at",
  "owner_id",
] as const;

const reservedPrefix = /^(orvano_|pg_)/;

/** Checks a table name; answers the message, or `null`. */
export function tableNameProblem(name: string): string | null {
  if (!namePattern.test(name)) {
    return nameRule;
  }
  if ((reservedTableNames as readonly string[]).includes(name)) {
    return `${name} is reserved. Choose another name.`;
  }
  if (reservedPrefix.test(name)) {
    return "Names can't start with orvano_ or pg_.";
  }
  return null;
}

/** Checks a column name; answers the message, or `null`. */
export function columnNameProblem(name: string): string | null {
  if (!namePattern.test(name)) {
    return nameRule;
  }
  if ((systemColumnNames as readonly string[]).includes(name)) {
    return `Every table already has ${name}.`;
  }
  if (reservedPrefix.test(name)) {
    return "Names can't start with orvano_ or pg_.";
  }
  return null;
}

/** Enum values (spec 0028, *Operations*). */
export const enumValuePattern = /^[A-Za-z0-9_][A-Za-z0-9_ .-]{0,62}$/;
export const enumValueRule =
  "Use up to 63 letters, digits, spaces, _, . or -, starting with a letter, digit or _.";
export const maxEnumValues = 100;

/** How a default is entered for a datetime column. */
export const datetimeModes = ["none", "now", "fixed"] as const;
export type DatetimeMode = (typeof datetimeModes)[number];

/** The fields of one column in a form: text as typed, turned into `add_column` by {@link toNewColumn}. */
export type ColumnFormValues = {
  name: string;
  type: ColumnTypeName;
  required: boolean;
  unique: boolean;
  /** The default as typed: "" is no default. A boolean column uses "true", "false" or "". */
  defaultText: string;
  /** A datetime column's default mode; "fixed" reads `defaultText`. */
  datetimeMode: DatetimeMode;
  values: string[];
  references: string;
  onDelete: OnDeleteValue;
  /** A file column's bucket (spec 0051); "" is none chosen. */
  bucket: string;
  onRowDelete: OnRowDeleteValue;
};

export const emptyColumn: ColumnFormValues = {
  name: "",
  type: "text",
  required: false,
  unique: false,
  defaultText: "",
  datetimeMode: "none",
  values: [],
  references: "",
  onDelete: "restrict",
  bucket: "",
  onRowDelete: "keep",
};

const decimalPattern = /^-?[0-9]{1,1000}(\.[0-9]{1,1000})?$/;
const integerPattern = /^-?[0-9]{1,19}$/;
/** ISO 8601 with a date, a time and an offset (`Z` or `+02:00`). */
const datetimePattern =
  /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,6})?)?(Z|[+-]\d{2}:\d{2})$/;
// Control characters other than tab (U+0009) and newline (U+000A).
const controlCharacters = /[\u0000-\u0008\u000B-\u001F\u007F]/;

/** The result of reading a default: the JSON value to send, none, or why it can't be sent. */
export type DefaultResult =
  | { kind: "none" }
  | { kind: "value"; value: unknown }
  | { kind: "error"; message: string };

/**
 * Reads a typed default as spec 0028's JSON per type (spec 0034, *Defaults*): an integer as a JSON number (refused
 * outside the safe integer range rather than rounded), a decimal and an enum value as strings, a datetime as `"now"`
 * or the time with its offset, a boolean, or a parsed JSON value.
 */
export function readDefault(
  type: string,
  text: string,
  datetimeMode: DatetimeMode = "none",
  values: readonly string[] = [],
): DefaultResult {
  if (type === "datetime") {
    if (datetimeMode === "none") {
      return { kind: "none" };
    }
    if (datetimeMode === "now") {
      return { kind: "value", value: "now" };
    }
    const time = text.trim();
    return datetimePattern.test(time) && !Number.isNaN(Date.parse(time))
      ? { kind: "value", value: time }
      : {
          kind: "error",
          message: "Use a time like 2026-12-08T09:30:00Z, with its offset.",
        };
  }
  if (type === "file" || type === "relation") {
    return { kind: "none" };
  }
  if (text === "") {
    return { kind: "none" };
  }
  switch (type) {
    case "text":
      if (text.length > 1000) {
        return { kind: "error", message: "Use at most 1,000 characters." };
      }
      return controlCharacters.test(text)
        ? {
            kind: "error",
            message: "Use no control characters other than tab and new line.",
          }
        : { kind: "value", value: text };
    case "integer": {
      const digits = text.trim();
      if (!integerPattern.test(digits)) {
        return { kind: "error", message: "Use a whole number, like 42." };
      }
      const big = BigInt(digits);
      if (
        big > BigInt(Number.MAX_SAFE_INTEGER) ||
        big < BigInt(Number.MIN_SAFE_INTEGER)
      ) {
        return {
          kind: "error",
          message:
            "Use a number between -9007199254740991 and 9007199254740991.",
        };
      }
      return { kind: "value", value: Number(big) };
    }
    case "decimal": {
      const digits = text.trim();
      return decimalPattern.test(digits)
        ? { kind: "value", value: digits }
        : { kind: "error", message: "Use a number like 12.50." };
    }
    case "boolean":
      return text === "true" || text === "false"
        ? { kind: "value", value: text === "true" }
        : { kind: "error", message: "Choose Yes or No." };
    case "enum":
      return values.includes(text)
        ? { kind: "value", value: text }
        : { kind: "error", message: "Choose one of the values." };
    case "json": {
      let value: unknown;
      try {
        value = JSON.parse(text);
      } catch {
        return { kind: "error", message: "Use valid JSON." };
      }
      if (value === null) {
        return {
          kind: "error",
          message: "A JSON column can't default to null.",
        };
      }
      const serialized = JSON.stringify(value);
      if (serialized.length > 10000) {
        return {
          kind: "error",
          message: "Use at most 10,000 characters of JSON.",
        };
      }
      return serialized.includes("\\u0000")
        ? { kind: "error", message: "JSON can't hold \\u0000." }
        : { kind: "value", value };
    }
    default:
      return { kind: "none" };
  }
}

/** A default as the field shows it when editing (the inverse of {@link readDefault}). */
export function defaultText(type: string, value: unknown): string {
  if (value === null || value === undefined) {
    return "";
  }
  if (type === "json") {
    return JSON.stringify(value, null, 2);
  }
  if (typeof value === "string") {
    return value === "now" && type === "datetime" ? "" : value;
  }
  return String(value);
}

/** The datetime mode of a stored default. */
export function datetimeModeOf(value: unknown): DatetimeMode {
  return value === null || value === undefined
    ? "none"
    : value === "now"
      ? "now"
      : "fixed";
}

/** Adds every problem of one column's fields to `ctx`, under `prefix` (spec 0028's shape rules, AC-4). */
export function checkColumn(
  v: ColumnFormValues,
  ctx: z.RefinementCtx,
  prefix: (string | number)[] = [],
  options: { checkName?: boolean; requireBucket?: boolean } = {},
) {
  const issue = (path: string, message: string) =>
    ctx.addIssue({ code: "custom", path: [...prefix, path], message });

  if (options.checkName !== false) {
    const name = columnNameProblem(v.name);
    if (name) {
      issue("name", name);
    }
  }
  if (v.type === "enum") {
    if (v.values.length === 0) {
      issue("values", "Add at least one value.");
    } else if (v.values.length > maxEnumValues) {
      issue("values", `Use at most ${maxEnumValues} values.`);
    }
  }
  if (v.type === "relation") {
    if (v.references === "") {
      issue("references", "Choose the table this column points at.");
    }
    if (v.required && v.onDelete === "set_null") {
      issue(
        "onDelete",
        "A required column can't be cleared. Choose another action or make it optional.",
      );
    }
  }
  if (v.type === "file" && v.bucket === "" && options.requireBucket !== false) {
    issue("bucket", "Choose the bucket this column's files live in.");
  }
  const result = readDefault(v.type, v.defaultText, v.datetimeMode, v.values);
  if (result.kind === "error") {
    issue("defaultText", result.message);
  }
}

/** The Zod schema of one column's form fields. */
export const columnFields = z.object({
  name: z.string(),
  type: z.enum(columnTypes),
  required: z.boolean(),
  unique: z.boolean(),
  defaultText: z.string(),
  datetimeMode: z.enum(datetimeModes),
  values: z.array(z.string()),
  references: z.string(),
  onDelete: z.enum(onDeleteValues),
  bucket: z.string(),
  onRowDelete: z.enum(onRowDeleteValues),
});

/** One column's form fields as `add_column` takes them; call after the fields pass {@link checkColumn}. */
export function toNewColumn(v: ColumnFormValues): NewColumn {
  const result = readDefault(v.type, v.defaultText, v.datetimeMode, v.values);
  return {
    column: v.name,
    column_type: v.type,
    required: v.required,
    default: result.kind === "value" ? result.value : null,
    unique: v.type === "json" ? false : v.unique,
    values: v.type === "enum" ? v.values : null,
    references: v.type === "relation" ? v.references : null,
    on_delete: v.type === "relation" ? v.onDelete : null,
    bucket: v.type === "file" ? v.bucket : null,
    on_row_delete: v.type === "file" ? v.onRowDelete : null,
  };
}

/** Each column type in people words, for the type select. */
export const columnTypeLabels: Record<ColumnTypeName, string> = {
  text: "Text",
  integer: "Integer",
  decimal: "Decimal",
  boolean: "Boolean",
  datetime: "Date and time",
  json: "JSON",
  enum: "Enum (one of a list)",
  file: "File",
  relation: "Relation (points at a row)",
};

/** Every problem of one column's fields, by field (the first message per field). */
export function columnErrors(
  v: ColumnFormValues,
  options: { checkName?: boolean; requireBucket?: boolean } = {},
): Partial<Record<keyof ColumnFormValues, string>> {
  const result = columnFields
    .superRefine((value, ctx) => checkColumn(value, ctx, [], options))
    .safeParse(v);
  const errors: Partial<Record<keyof ColumnFormValues, string>> = {};
  if (!result.success) {
    for (const issue of result.error.issues) {
      const key = issue.path[0] as keyof ColumnFormValues;
      errors[key] ??= issue.message;
    }
  }
  return errors;
}

/** A stored column as form fields, for the Edit dialog. */
export function columnToForm(column: {
  name: string;
  type: string;
  required: boolean;
  default: unknown;
  values: string[] | null;
  references: string | null;
  on_delete: string | null;
  bucket?: string | null;
  on_row_delete?: string | null;
}): ColumnFormValues {
  return {
    name: column.name,
    type: (columnTypes as readonly string[]).includes(column.type)
      ? (column.type as ColumnTypeName)
      : "text",
    required: column.required,
    unique: false,
    defaultText:
      column.type === "datetime" && column.default === "now"
        ? ""
        : defaultText(column.type, column.default),
    datetimeMode:
      column.type === "datetime" ? datetimeModeOf(column.default) : "none",
    values: column.values ?? [],
    references: column.references ?? "",
    onDelete: (onDeleteValues as readonly string[]).includes(
      column.on_delete ?? "",
    )
      ? (column.on_delete as OnDeleteValue)
      : "restrict",
    bucket: column.bucket ?? "",
    onRowDelete: column.on_row_delete === "delete" ? "delete" : "keep",
  };
}
