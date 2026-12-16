import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import type { DbSqlResult, ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

import { defaultDatabase } from "../database-name";

/** The Row limit choices (spec 0039, AC-20), sent as `max_rows`. */
export const rowLimits = [100, 500, 1000] as const;
export type RowLimit = (typeof rowLimits)[number];
export const defaultRowLimit: RowLimit = 500;

/** How long after the last keystroke the editor's text is saved (AC-20). */
export const saveDelayMs = 300;

/** Values longer than this many characters are cut in the grid, with a "Show full value" button (AC-21). */
export const cellLimit = 200;

/** Runs one query (`sql_query.run`) in one database of a project; `signal` stops it. */
export function runSql(
  project: string,
  database: string,
  sql: string,
  maxRows: RowLimit,
  signal: AbortSignal,
): Promise<DbSqlResult> {
  return management.sqlQuery.run(
    database,
    { sql, max_rows: maxRows },
    { project: project as ProjectId, signal },
  );
}

/**
 * The `sessionStorage` key of one database's editor text (AC-20; spec 0094, AC-26): the project's own key for
 * `default`, as before there were databases, and the database's name after it for any other.
 */
export function storageKey(project: string, database: string) {
  return database === defaultDatabase
    ? `orvano.sql.${project}`
    : `orvano.sql.${project}.${database}`;
}

/** The saved editor text of a database, or "" when there is none or storage is not available. */
export function readSaved(project: string, database: string): string {
  try {
    return window.sessionStorage.getItem(storageKey(project, database)) ?? "";
  } catch {
    return "";
  }
}

/** Saves a database's editor text; the page works without storage, so a failure is ignored. */
export function writeSaved(project: string, database: string, text: string) {
  try {
    if (text === "") {
      window.sessionStorage.removeItem(storageKey(project, database));
    } else {
      window.sessionStorage.setItem(storageKey(project, database), text);
    }
  } catch {
    // Storage is full, blocked or missing: the text just is not kept.
  }
}

/** A row count in words, in plain digits: `No rows`, `1 row`, `12 rows`. */
export function rowsInWords(count: number): string {
  return count === 0 ? "No rows" : count === 1 ? "1 row" : `${count} rows`;
}

/**
 * What the live region says after a run (AC-21): `12 rows in 34 ms`, then the notes for cut rows and cut values.
 */
export function resultSummary(result: DbSqlResult): string {
  const first = `${rowsInWords(result.row_count)} in ${result.duration_ms} ms`;
  const notes: string[] = [];
  if (result.truncated) {
    notes.push(
      `Showing the first ${result.row_count} rows. The query returned more.`,
    );
  }
  if (result.values_truncated) {
    notes.push("Some long values were cut at 10,000 characters.");
  }
  return notes.length === 0 ? first : `${first}. ${notes.join(" ")}`;
}

const titles: Record<string, string> = {
  "db.sql_not_a_query": "Only queries can run here",
  "db.sql_read_only": "Writes are not allowed",
  "db.sql_timeout": "The query took too long",
  "db.sql_failed": "The query failed",
  "db.sql_busy": "Too many queries are running",
  "db.sql_unavailable": "The console cannot reach the database",
  "internal.error": "The query could not be recorded",
};

/** A failed run as the error box shows it (AC-22): a title per code, the problem's detail and hint. */
export function sqlProblem(error: unknown): {
  title: string;
  detail: string;
  hint: string;
} {
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "The console cannot reach Orvano",
      detail: error.message,
      hint: "Check that Orvano is running and your connection works, then run the query again.",
    };
  }
  if (error instanceof OrvanoApiError) {
    return {
      title: titles[error.code] ?? "The query could not run",
      detail: error.detail,
      hint: error.hint,
    };
  }
  return {
    title: "The query could not run",
    detail: error instanceof Error ? error.message : String(error),
    hint: "Run the query again. If it keeps failing, check the Orvano logs.",
  };
}

/** Whether a failure is a `400` whose field errors go under the editor (AC-22). */
export function isFieldProblem(error: unknown): error is OrvanoApiError {
  return (
    error instanceof OrvanoApiError &&
    error.code === "request.validation_failed" &&
    error.errors.length > 0
  );
}
