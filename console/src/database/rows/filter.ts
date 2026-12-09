import type { ColumnModel } from "@orvano/management";

import { formatTime } from "@/audit-log/audit-events";

import { kindOf, type ValueKind } from "./rows";

/** The API's filter operators (spec 0032, AC-9). */
export const filterOps = [
  "eq",
  "neq",
  "gt",
  "gte",
  "lt",
  "lte",
  "contains",
  "in",
  "is_null",
] as const;
export type FilterOp = (typeof filterOps)[number];

/** One condition: `values` holds one value, the `in` list, or `true`/`false` for `is_null`. */
export type Condition = { column: string; op: FilterOp; values: string[] };

/** The limits the API puts on `filter` (spec 0032). */
export const maxConditions = 20;
export const maxFilterLength = 4096;
export const maxSortKeys = 3;

/** A choice of the "+ Filter" popover's operator select: an op, plus the value `boolean` and `is empty` fix. */
export type OperatorChoice = {
  id: string;
  label: string;
  op: FilterOp;
  /** A value the choice sends itself (`is true`, `is empty`); no value input then. */
  fixed?: string;
};

const empty: OperatorChoice[] = [
  { id: "empty", label: "is empty", op: "is_null", fixed: "true" },
  { id: "not_empty", label: "is not empty", op: "is_null", fixed: "false" },
];
const isIsNot: OperatorChoice[] = [
  { id: "eq", label: "is", op: "eq" },
  { id: "neq", label: "is not", op: "neq" },
];
const compare: OperatorChoice[] = [
  { id: "eq", label: "=", op: "eq" },
  { id: "neq", label: "≠", op: "neq" },
  { id: "gt", label: ">", op: "gt" },
  { id: "gte", label: "≥", op: "gte" },
  { id: "lt", label: "<", op: "lt" },
  { id: "lte", label: "≤", op: "lte" },
];

/** The operators a column's type allows (spec 0037, _Filter operators_). */
export function operatorsFor(kind: ValueKind): OperatorChoice[] {
  switch (kind) {
    case "text":
      return [
        ...isIsNot,
        { id: "contains", label: "contains", op: "contains" },
        ...empty,
      ];
    case "integer":
    case "decimal":
    case "datetime":
      return [...compare, ...empty];
    case "boolean":
      return [
        { id: "true", label: "is true", op: "eq", fixed: "true" },
        { id: "false", label: "is false", op: "eq", fixed: "false" },
        ...empty,
      ];
    case "enum":
      return [...isIsNot, { id: "in", label: "is one of", op: "in" }, ...empty];
    case "json":
      return empty;
    default:
      return [...isIsNot, ...empty];
  }
}

/** The columns the sort select offers: every column but `json` ones (AC-9). */
export function sortable(column: ColumnModel): boolean {
  return column.type !== "json";
}

// ---- building

/** A value in double quotes with `"` and `\` escaped (every value is quoted, spec 0037 Decision). */
export function quote(value: string): string {
  return `"${value.replace(/[\\"]/g, (c) => `\\${c}`)}"`;
}

/** One condition as the API's text: `col.op."v"`, `col.in.("a","b")` or the bare `col.is_null.true`. */
export function conditionText(c: Condition): string {
  if (c.op === "is_null") {
    return `${c.column}.is_null.${c.values[0]}`;
  }
  if (c.op === "in") {
    return `${c.column}.in.(${c.values.map(quote).join(",")})`;
  }
  return `${c.column}.${c.op}.${quote(c.values[0] ?? "")}`;
}

/** The `filter` string: the conditions joined by `,`. */
export function filterText(conditions: Condition[]): string {
  return conditions.map(conditionText).join(",");
}

// ---- parsing (the grammar of spec 0032 AC-9, accepting bare values too)

const namePattern = /^[a-z][a-z0-9_]{0,62}$/;

class FilterSyntaxError extends Error {}

/** Parses a `filter` string into conditions, or `null` when it does not fit the grammar. Never repairs a value. */
export function parseFilter(text: string): Condition[] | null {
  if (text.length > maxFilterLength) {
    return null;
  }
  try {
    return readConditions(text);
  } catch (error) {
    if (error instanceof FilterSyntaxError) {
      return null;
    }
    throw error;
  }
}

function readConditions(text: string): Condition[] {
  const conditions: Condition[] = [];
  let at = 0;
  const fail = (): never => {
    throw new FilterSyntaxError();
  };
  const expect = (c: string) => {
    if (text[at] !== c) {
      fail();
    }
    at++;
  };
  const readName = () => {
    const start = at;
    while (at < text.length && /[a-z0-9_]/.test(text[at])) {
      at++;
    }
    const name = text.slice(start, at);
    if (!namePattern.test(name)) {
      fail();
    }
    return name;
  };
  const readScalar = () => {
    if (text[at] === '"') {
      at++;
      let value = "";
      for (;;) {
        if (at >= text.length) {
          fail();
        }
        const c = text[at++];
        if (c === '"') {
          return value;
        }
        if (c === "\\") {
          if (text[at] === '"' || text[at] === "\\") {
            value += text[at++];
            continue;
          }
          fail();
        }
        value += c;
      }
    }
    const start = at;
    while (at < text.length && !',()"'.includes(text[at])) {
      at++;
    }
    if (at === start || text[at] === "(" || text[at] === '"') {
      fail();
    }
    return text.slice(start, at);
  };

  for (;;) {
    const column = readName();
    expect(".");
    const opStart = at;
    while (at < text.length && text[at] !== ".") {
      at++;
    }
    const op = text.slice(opStart, at) as FilterOp;
    if (!filterOps.includes(op)) {
      fail();
    }
    expect(".");
    const values: string[] = [];
    if (op === "in") {
      expect("(");
      for (;;) {
        values.push(readScalar());
        if (text[at] === ",") {
          at++;
          continue;
        }
        expect(")");
        break;
      }
    } else {
      values.push(readScalar());
    }
    conditions.push({ column, op, values });
    if (conditions.length > maxConditions) {
      fail();
    }
    if (at === text.length) {
      return conditions;
    }
    expect(",");
  }
}

/** One sort key: a column and its direction. */
export type SortKey = { column: string; descending: boolean };

/** Parses a `sort` string (spec 0032 AC-11), or `null` when it does not fit: 1 to 3 names, each maybe after a `-`. */
export function parseSort(text: string): SortKey[] | null {
  const parts = text.split(",");
  if (parts.length > maxSortKeys) {
    return null;
  }
  const keys: SortKey[] = [];
  for (const part of parts) {
    const descending = part.startsWith("-");
    const column = descending ? part.slice(1) : part;
    if (!namePattern.test(column)) {
      return null;
    }
    keys.push({ column, descending });
  }
  return keys;
}

/** The `sort` string of keys. */
export function sortText(keys: SortKey[]): string {
  return keys.map((k) => `${k.descending ? "-" : ""}${k.column}`).join(",");
}

/** "Sort: created_at ↓", "Sort: status ↑, created_at ↓", or "Sort: none" (AC-9). */
export function sortLabel(keys: SortKey[]): string {
  return keys.length === 0
    ? "Sort: none"
    : `Sort: ${keys.map((k) => `${k.column} ${k.descending ? "↓" : "↑"}`).join(", ")}`;
}

// ---- chip words

/** How a value reads in a chip: a datetime as local time, else as written (an empty one as `""`). */
function valueWords(kind: ValueKind | undefined, value: string): string {
  if (value === "") {
    return '""';
  }
  if (kind === "datetime") {
    const time = Date.parse(value);
    if (!Number.isNaN(time)) {
      return formatTime(value);
    }
  }
  return value;
}

/**
 * A chip's text (spec 0037, _Filter operators_): `<column> <operator words> <value>`, such as "title contains leek",
 * "views ≥ 10", "cuisine is one of French, Thai" or "author_id is empty". A condition whose column or operator the
 * table no longer has reads as its own text. `labels` holds the display values picked for relation values.
 */
export function chipText(
  condition: Condition,
  columns: ColumnModel[],
  labels: ReadonlyMap<string, string> = new Map(),
): string {
  const column = columns.find((c) => c.name === condition.column);
  if (!column) {
    return conditionText(condition);
  }
  const kind = kindOf(column);
  const value = condition.values[0] ?? "";
  if (condition.op === "is_null") {
    if (value === "true") {
      return `${column.name} is empty`;
    }
    if (value === "false") {
      return `${column.name} is not empty`;
    }
    return conditionText(condition);
  }
  if (kind === "boolean" && condition.op === "eq") {
    return value === "true" || value === "false"
      ? `${column.name} is ${value}`
      : conditionText(condition);
  }
  const choice = operatorsFor(kind).find(
    (o) => o.op === condition.op && o.fixed === undefined,
  );
  if (!choice) {
    return conditionText(condition);
  }
  if (condition.op === "in") {
    return `${column.name} is one of ${condition.values.map((v) => valueWords(kind, v)).join(", ")}`;
  }
  const shown =
    kind === "relation"
      ? (labels.get(`${column.name}:${value}`) ?? valueWords(kind, value))
      : valueWords(kind, value);
  return `${column.name} ${choice.label} ${shown}`;
}
