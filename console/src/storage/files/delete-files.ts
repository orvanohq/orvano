import { OrvanoApiError } from "orvano";

import { deleteFile } from "./files";

/** A file to delete: its ID and the name the dialog shows. */
export type Doomed = { id: string; name: string };

export type DeleteRun = {
  deleted: Doomed[];
  /** The file that failed, with the problem's words, and the ones not tried after it. */
  failed: { file: Doomed; problem: string } | null;
  notTried: Doomed[];
};

function deleted(error: unknown) {
  return (
    error instanceof OrvanoApiError && error.code === "storage.file_not_found"
  );
}

/**
 * Deletes the files one at a time, in order (spec 0052, AC-19). A file someone else deleted meanwhile (`404`) counts as
 * deleted; any other failure stops the run.
 */
export async function deleteInOrder(
  project: string,
  bucket: string,
  files: readonly Doomed[],
  onProgress: (done: number) => void,
): Promise<DeleteRun> {
  const done: Doomed[] = [];
  for (const [index, file] of files.entries()) {
    try {
      await deleteFile(project, bucket, file.id);
    } catch (error) {
      if (!deleted(error)) {
        return {
          deleted: done,
          failed: {
            file,
            problem:
              error instanceof OrvanoApiError
                ? error.detail
                : "Could not reach Orvano.",
          },
          notTried: files.slice(index + 1),
        };
      }
    }
    done.push(file);
    onProgress(done.length);
  }
  return { deleted: done, failed: null, notTried: [] };
}
