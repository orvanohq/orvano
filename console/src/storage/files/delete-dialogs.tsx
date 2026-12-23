import { announce } from "@/palette/store";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useState } from "react";

import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";

import { browseBucketKey } from "./browse";
import { deleteInOrder, type DeleteRun, type Doomed } from "./delete-files";
import { fileKey } from "./files";

/** How many names the bulk question lists before "and M more" (AC-19). */
const listed = 10;

/**
 * Delete one or several files (spec 0052, AC-19): one file asks "Delete <name>?", several "Delete N files?" with up to
 * 10 names. They go one at a time with progress; a failure stops the run and says which were deleted and which not.
 */
export function DeleteFilesDialog({
  project,
  bucket,
  files,
  onOpenChange,
  onDeleted,
  onCloseAutoFocus,
}: {
  project: string;
  bucket: string;
  /** The files to delete; `null` keeps the dialog closed. */
  files: readonly Doomed[] | null;
  onOpenChange: (open: boolean) => void;
  /** Called with the IDs deleted, when the run ends. */
  onDeleted: (ids: string[]) => void;
  onCloseAutoFocus?: (event: Event) => void;
}) {
  const client = useQueryClient();
  const [progress, setProgress] = useState<number | null>(null);
  const [result, setResult] = useState<DeleteRun | null>(null);
  const list = files ?? [];
  const one = list.length === 1;
  const busy = progress !== null && result === null;

  const close = (next: boolean) => {
    if (busy) {
      return;
    }
    if (!next) {
      setProgress(null);
      setResult(null);
    }
    onOpenChange(next);
  };

  const run = async () => {
    setProgress(0);
    const outcome = await deleteInOrder(project, bucket, list, setProgress);
    for (const file of outcome.deleted) {
      client.removeQueries({ queryKey: fileKey(project, bucket, file.id) });
    }
    void client.invalidateQueries({
      queryKey: browseBucketKey(project, bucket),
    });
    onDeleted(outcome.deleted.map((f) => f.id));
    if (outcome.failed === null) {
      announce(
        outcome.deleted.length === 1
          ? `${outcome.deleted[0].name} is deleted.`
          : `${outcome.deleted.length} files are deleted.`,
      );
      setProgress(null);
      onOpenChange(false);
      return;
    }
    setResult(outcome);
  };

  return (
    <Dialog open={files !== null} onOpenChange={close}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle className="break-all">
            {one ? `Delete ${list[0].name}?` : `Delete ${list.length} files?`}
          </DialogTitle>
          <DialogDescription>
            {one
              ? "Signed links to it stop working. This cannot be undone."
              : "Signed links to them stop working. This cannot be undone."}
          </DialogDescription>
        </DialogHeader>
        {!one && (
          <ul className="ml-4 list-disc font-mono text-mono-small break-all text-ink">
            {list.slice(0, listed).map((f) => (
              <li key={f.id}>{f.name}</li>
            ))}
            {list.length > listed && (
              <li className="list-none font-sans text-small text-ink-muted">
                and {list.length - listed} more
              </li>
            )}
          </ul>
        )}
        <p role="status" className="text-small text-ink empty:hidden">
          {busy && !one
            ? `Deleting ${Math.min((progress ?? 0) + 1, list.length)} of ${list.length}…`
            : ""}
        </p>
        {result?.failed && (
          <div
            role="alert"
            className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink"
          >
            <p className="font-semibold">
              {result.failed.file.name} was not deleted: {result.failed.problem}
            </p>
            <p>
              {result.deleted.length === 0
                ? "No file was deleted."
                : `Deleted: ${result.deleted.map((f) => f.name).join(", ")}.`}
            </p>
            <p>
              Not deleted:{" "}
              {[result.failed.file, ...result.notTried]
                .map((f) => f.name)
                .join(", ")}
              .
            </p>
          </div>
        )}
        <DialogFooter>
          <Button
            variant="secondary"
            disabled={busy}
            onClick={() => close(false)}
          >
            {result ? "Done" : "Cancel"}
          </Button>
          {!result && (
            <Button
              variant="destructive"
              disabled={busy}
              onClick={() => void run()}
            >
              {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
              {one ? "Delete file" : `Delete ${list.length} files`}
            </Button>
          )}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
