"use client";

import { useQueryClient } from "@tanstack/react-query";
import { FileUp, Loader2, Pencil, Trash2 } from "lucide-react";
import { useRef, useState } from "react";
import { OrvanoApiError } from "orvano";

import type { StoredFile } from "@orvano/management";

import { Button } from "@/components/ui/button";

import { browseBucketKey } from "./browse";
import { DeleteFilesDialog } from "./delete-dialogs";
import { EditFileDialog } from "./edit-file-dialog";
import { fileKey, replaceFile } from "./files";

function replaceProblem(error: unknown) {
  if (error instanceof OrvanoApiError) {
    return error.code === "storage.file_too_large"
      ? `${error.detail} To store a larger file, upload it as a new file.`
      : error.detail;
  }
  return "Could not reach Orvano. Try again.";
}

/**
 * The file sheet's changes for developers and admins (spec 0052, AC-13, AC-19): Edit, Replace (one request, so the
 * instance's one request limit applies) and Delete.
 */
export function FileChanges({
  project,
  bucket,
  file,
  onDeleted,
}: {
  project: string;
  bucket: string;
  file: StoredFile;
  onDeleted: () => void;
}) {
  const client = useQueryClient();
  const [editing, setEditing] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [replacing, setReplacing] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const [status, setStatus] = useState("");
  const editButton = useRef<HTMLButtonElement>(null);
  const deleteButton = useRef<HTMLButtonElement>(null);
  const picker = useRef<HTMLInputElement>(null);

  const replace = async (picked: File) => {
    setReplacing(true);
    setProblem(null);
    setStatus("");
    try {
      const next = await replaceFile(project, bucket, file.id, picked);
      client.setQueryData(fileKey(project, bucket, file.id), next);
      void client.invalidateQueries({
        queryKey: browseBucketKey(project, bucket),
      });
      setStatus("File replaced.");
    } catch (error) {
      setProblem(replaceProblem(error));
    } finally {
      setReplacing(false);
    }
  };

  return (
    <>
      <Button
        ref={editButton}
        variant="secondary"
        onClick={() => setEditing(true)}
      >
        <Pencil aria-hidden="true" />
        Edit
      </Button>
      <Button
        variant="secondary"
        disabled={replacing}
        aria-busy={replacing || undefined}
        onClick={() => picker.current?.click()}
      >
        {replacing ? (
          <Loader2 aria-hidden="true" className="animate-spin" />
        ) : (
          <FileUp aria-hidden="true" />
        )}
        Replace
      </Button>
      <input
        ref={picker}
        type="file"
        hidden
        aria-hidden="true"
        tabIndex={-1}
        data-testid="replace-input"
        onChange={(event) => {
          const picked = event.currentTarget.files?.[0];
          event.currentTarget.value = "";
          if (picked) {
            void replace(picked);
          }
        }}
      />
      <Button
        ref={deleteButton}
        variant="destructive"
        onClick={() => setDeleting(true)}
      >
        <Trash2 aria-hidden="true" />
        Delete
      </Button>
      <div className="basis-full empty:hidden">
        {problem && (
          <p role="alert" className="text-small text-danger-ink">
            {problem}
          </p>
        )}
      </div>
      <p role="status" className="basis-full text-small text-ink empty:hidden">
        {status}
      </p>
      <EditFileDialog
        project={project}
        bucket={bucket}
        file={file}
        open={editing}
        onOpenChange={setEditing}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          editButton.current?.focus();
        }}
      />
      <DeleteFilesDialog
        project={project}
        bucket={bucket}
        files={deleting ? [{ id: file.id, name: file.name }] : null}
        onOpenChange={setDeleting}
        onDeleted={(ids) => {
          if (ids.includes(file.id)) {
            onDeleted();
          }
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          deleteButton.current?.focus();
        }}
      />
    </>
  );
}
