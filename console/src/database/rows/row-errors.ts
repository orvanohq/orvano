import type { ColumnModel } from "@orvano/management";
import { OrvanoApiError } from "orvano";

import { problemWords } from "../field-errors";

/** A failed insert, save or delete as the sheet shows it (AC-15). */
export type SheetProblem = {
  /** Messages on fields, by column name. */
  fields: Record<string, string>;
  /** The alert at the top of the sheet, or `null` when everything sits on fields. */
  alert: { title: string; body: string; entries: string[] } | null;
  /** The row no longer exists: the sheet keeps only Close. */
  gone: boolean;
  /** The table changed: the schema is read again. */
  schemaChanged: boolean;
};

/** The columns a unique violation names in its detail ("… this value of slug, title."). */
function uniqueColumns(detail: string, names: Set<string>): string[] {
  const match = /value of (.+)\.$/.exec(detail);
  return match ? match[1].split(", ").filter((c) => names.has(c)) : [];
}

/** Maps a failed call in the sheet onto fields and the alert, per AC-15. */
export function sheetProblem(
  error: unknown,
  columns: ColumnModel[],
): SheetProblem {
  const names = new Set(columns.map((c) => c.name));
  const result: SheetProblem = {
    fields: {},
    alert: null,
    gone: false,
    schemaChanged: false,
  };
  if (!(error instanceof OrvanoApiError)) {
    result.alert = { ...problemWords(error), entries: [] };
    return result;
  }
  switch (error.code) {
    case "request.validation_failed": {
      const entries: string[] = [];
      for (const e of error.errors) {
        if (names.has(e.field)) {
          result.fields[e.field] ??= e.detail;
        } else {
          entries.push(e.detail);
        }
      }
      if (entries.length > 0 || Object.keys(result.fields).length === 0) {
        result.alert = { title: error.detail, body: error.hint, entries };
      }
      return result;
    }
    case "request.unknown_field":
    case "request.invalid":
      result.alert = {
        title: error.detail,
        body: error.hint,
        entries: error.errors.map((e) => e.detail),
      };
      return result;
    case "db.relation_not_found": {
      const field = error.errors.find((e) => names.has(e.field))?.field;
      if (field) {
        const target = columns.find((c) => c.name === field)?.references;
        result.fields[field] =
          `No row in ${target ?? "the target table"} has this ID.`;
      } else {
        result.alert = { title: error.detail, body: error.hint, entries: [] };
      }
      return result;
    }
    case "db.unique_violation": {
      const unique = uniqueColumns(error.detail, names);
      for (const c of unique) {
        result.fields[c] = "Another row already has this value.";
      }
      result.alert = {
        title:
          unique.length > 0
            ? `Another row already has this ${unique.join(", ")}.`
            : "Another row already has this value.",
        body: error.hint,
        entries: [],
      };
      return result;
    }
    case "db.schema_changed":
      result.schemaChanged = true;
      result.alert = {
        title: "The table changed while you worked.",
        body: "Check the fields and try again.",
        entries: [],
      };
      return result;
    case "db.row_locked":
      result.alert = {
        title: "Another change holds this row.",
        body: "Try again in a moment.",
        entries: [],
      };
      return result;
    case "db.row_not_found":
      result.gone = true;
      result.alert = {
        title: "This row no longer exists.",
        body: "Someone deleted it. Close the sheet to go back to the rows.",
        entries: [],
      };
      return result;
    default:
      result.alert = { title: error.title, body: error.hint, entries: [] };
      return result;
  }
}
