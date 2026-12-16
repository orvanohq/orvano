import type { ProjectId } from "@orvano/management";
import { OrvanoApiError } from "orvano";

import { management } from "@/lib/api/transport";

import { problemWords } from "../field-errors";

/** A row that could not be deleted, with why (AC-16). */
export type DeleteFailure = { id: string; reason: string };

/** What a delete run did: how many rows are gone and which failed. */
export type DeleteReport = { deleted: number; failed: DeleteFailure[] };

/** Why one delete failed, in words: the problem's detail, or the wait of a `429`. */
export function deleteReason(error: unknown): string {
  if (error instanceof OrvanoApiError) {
    if (error.status === 429) {
      return error.retryAfter !== null
        ? `Too many requests; try again in ${error.retryAfter} seconds.`
        : "Too many requests; try again later.";
    }
    return error.detail;
  }
  return problemWords(error).title;
}

/**
 * Deletes rows one at a time, in the order given (AC-16). A failure does not stop the run, and a row already gone
 * (`db.row_not_found`) counts as deleted. `onProgress` hears the number of the row being deleted.
 */
export async function deleteRows(
  project: string,
  database: string,
  table: string,
  ids: readonly string[],
  onProgress: (index: number) => void,
): Promise<DeleteReport> {
  const report: DeleteReport = { deleted: 0, failed: [] };
  for (const [i, id] of ids.entries()) {
    onProgress(i + 1);
    try {
      await management.tableRow.delete(database, table, id, {
        project: project as ProjectId,
      });
      report.deleted++;
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "db.row_not_found"
      ) {
        report.deleted++;
      } else {
        report.failed.push({ id, reason: deleteReason(error) });
      }
    }
  }
  return report;
}
