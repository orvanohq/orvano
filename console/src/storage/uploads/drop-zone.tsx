import { Upload } from "lucide-react";
import { useRef, useState, type DragEvent, type ReactNode } from "react";

import type { Bucket } from "@orvano/management";

import { Button } from "@/components/ui/button";
import { useProject } from "@/projects/projects";
import { usePaletteAction } from "@/palette/intent";
import { announce } from "@/palette/store";

import { TooManyFiles, entriesOf, picksOf, walk } from "./drop";
import { enqueue, type UploadPick } from "./queue";

export type UploadTarget = {
  project: string;
  bucket: Bucket;
  /** The folder files land in. */
  folder: string;
  /** Names already shown in the folder. */
  existing: ReadonlySet<string>;
};

function useSend(target: UploadTarget) {
  const projectName = useProject(target.project).data?.name ?? target.project;
  return (picks: UploadPick[]) =>
    enqueue(
      {
        project: target.project,
        projectName,
        bucket: target.bucket.name,
        folder: target.folder,
        maxFileSize: target.bucket.max_file_size,
        existing: target.existing,
      },
      picks,
    );
}

/** Upload: a picker for several files, the keyboard equal of dragging (spec 0052, AC-14, AC-22). */
export function UploadButton({
  target,
  onProblem,
}: {
  target: UploadTarget;
  onProblem: (text: string | null) => void;
}) {
  const input = useRef<HTMLInputElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const send = useSend(target);
  // The command palette's Upload files opens the same picker; a browser that wants a fresh click for it gets the
  // Upload button focused instead (spec 0088).
  usePaletteAction(
    "storage.upload",
    () => {
      // Not `showPicker()`: WebKit says it worked and opens nothing. `click()` never fails aloud, so ask first.
      if (navigator.userActivation.isActive) {
        input.current?.click();
      } else {
        button.current?.focus();
        announce("Press Enter to choose files.");
      }
    },
    { enabled: true, target: target.bucket.name },
  );
  return (
    <>
      <Button ref={button} onClick={() => input.current?.click()}>
        <Upload aria-hidden="true" />
        Upload
      </Button>
      <input
        ref={input}
        type="file"
        multiple
        hidden
        aria-hidden="true"
        tabIndex={-1}
        onChange={(event) => {
          const list = event.currentTarget.files;
          if (list && list.length > 0) {
            try {
              send(picksOf(list, target.folder));
              onProblem(null);
            } catch (error) {
              onProblem(
                error instanceof TooManyFiles
                  ? error.message
                  : "The files could not be read.",
              );
            }
          }
          event.currentTarget.value = "";
        }}
      />
    </>
  );
}

const hasFiles = (event: DragEvent) =>
  Array.from(event.dataTransfer.types).includes("Files");

/**
 * The Files tab as a drop target (AC-14): outlined with "Drop to upload to <bucket>/<prefix>" while files are dragged
 * over it; a folder keeps its relative paths; the whole drop is counted before anything is queued. A viewer's drop
 * only says the role it needs.
 */
export function DropZone({
  target,
  canUpload,
  onProblem,
  children,
}: {
  target: UploadTarget;
  canUpload: boolean;
  onProblem: (text: string | null) => void;
  children: ReactNode;
}) {
  const [over, setOver] = useState(false);
  const depth = useRef(0);
  const send = useSend(target);
  const where = `${target.bucket.name}/${target.folder}`;

  return (
    <div
      className={`relative flex flex-col gap-4 rounded-md ${over ? "outline-2 outline-offset-4 outline-brand outline-dashed" : ""}`}
      onDragEnter={(event) => {
        if (!hasFiles(event)) {
          return;
        }
        event.preventDefault();
        depth.current += 1;
        setOver(true);
      }}
      onDragOver={(event) => {
        if (hasFiles(event)) {
          event.preventDefault();
          event.dataTransfer.dropEffect = canUpload ? "copy" : "none";
        }
      }}
      onDragLeave={() => {
        depth.current = Math.max(0, depth.current - 1);
        if (depth.current === 0) {
          setOver(false);
        }
      }}
      onDrop={(event) => {
        if (!hasFiles(event)) {
          return;
        }
        event.preventDefault();
        depth.current = 0;
        setOver(false);
        if (!canUpload) {
          onProblem("Uploading needs the developer role.");
          return;
        }
        const entries = entriesOf(event.dataTransfer);
        const plain = Array.from(event.dataTransfer.files);
        void (async () => {
          try {
            const picks = entries
              ? await walk(entries, target.folder)
              : picksOf(plain, target.folder);
            onProblem(null);
            send(picks);
          } catch (error) {
            onProblem(
              error instanceof TooManyFiles
                ? error.message
                : "The dropped files could not be read.",
            );
          }
        })();
      }}
    >
      {over && (
        <div className="pointer-events-none absolute inset-x-0 top-0 z-10 flex justify-center">
          <p className="rounded-md border border-brand bg-surface px-3 py-1.5 text-small font-semibold text-brand-ink shadow-popover">
            {canUpload
              ? `Drop to upload to ${where}`
              : "Uploading needs the developer role."}
          </p>
        </div>
      )}
      {children}
    </div>
  );
}
