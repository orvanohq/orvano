import { OrvanoApiError, OrvanoNetworkError } from "orvano";

/** A problem entry the dialog shows in its alert, not on a field. */
export type AlertEntry = { field: string; detail: string };

/** A failed plan split for a dialog (spec 0034, AC-13, *Field errors*): messages on fields, the rest for the alert. */
export type SplitProblem<K extends string> = {
  fields: Partial<Record<K, string>>;
  /** The problem's own words when anything is left for the alert, else `null`. */
  alert: { title: string; body: string; entries: AlertEntry[] } | null;
};

/** The parts of `operations[3].values[1]`: `3` and `values`, and the rest (`[1]`). */
export function operationPath(
  field: string,
): { index: number; name: string; rest: string } | null {
  const match = /^operations\[(\d+)\]\.([a-z_]+)(.*)$/.exec(field);
  return match
    ? { index: Number(match[1]), name: match[2], rest: match[3] }
    : null;
}

/** A problem's title and body as the console shows a failed call. */
export function problemWords(error: unknown): { title: string; body: string } {
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  if (error instanceof OrvanoApiError) {
    return { title: error.detail, body: error.hint };
  }
  return {
    title: "Something went wrong",
    body: "Try again. If it keeps failing, check the Orvano logs.",
  };
}

/**
 * Splits a failed plan: each `errors` entry whose field `resolve` maps goes on that form field (the first message wins),
 * every other entry goes to the alert with the problem's title. Only validation problems are split; anything else is
 * all alert.
 */
export function splitProblem<K extends string>(
  error: unknown,
  resolve: (field: string) => K | undefined,
): SplitProblem<K> {
  const words = problemWords(error);
  if (
    !(error instanceof OrvanoApiError) ||
    (error.code !== "request.validation_failed" &&
      error.code !== "db.migration_invalid")
  ) {
    return { fields: {}, alert: { ...words, entries: [] } };
  }
  const fields: Partial<Record<K, string>> = {};
  const entries: AlertEntry[] = [];
  for (const e of error.errors) {
    const key = resolve(e.field);
    if (key === undefined) {
      entries.push({ field: e.field, detail: e.detail });
    } else if (fields[key] === undefined) {
      fields[key] = e.detail;
    }
  }
  return {
    fields,
    alert:
      entries.length > 0 || Object.keys(fields).length === 0
        ? { ...words, entries }
        : null,
  };
}

/** The column form field a server field of an `add_column` names (spec 0034, *Field errors*). */
export function columnFieldOf(name: string): string | undefined {
  switch (name) {
    case "column":
    case "new_name":
      return "name";
    case "column_type":
      return "type";
    case "required":
      return "required";
    case "default":
    case "drop_default":
      return "defaultText";
    case "values":
      return "values";
    case "references":
      return "references";
    case "on_delete":
      return "onDelete";
    case "bucket":
      return "bucket";
    case "on_row_delete":
      return "onRowDelete";
    case "unique":
      return "unique";
    default:
      return undefined;
  }
}
