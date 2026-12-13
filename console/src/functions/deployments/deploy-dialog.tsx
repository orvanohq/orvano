"use client";

import { useQueryClient } from "@tanstack/react-query";
import { FileArchive, Loader2, Upload } from "lucide-react";
import { useId, useRef, useState, type RefObject } from "react";

import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Label } from "@/components/ui/label";
import { cn } from "@/lib/utils";

import { functionKey } from "../functions";
import { bytesText } from "../text";
import { ProblemAlert } from "../problem-alert";
import { uploadBuild } from "./builds";

/** The archive types the server reads (spec 0055, AC-6). */
const archive = /\.(zip|tar\.gz|tgz)$/i;

/**
 * Deploy (spec 0068, AC-4): one `.zip`, `.tar.gz` or `.tgz`, and whether a success goes live. The upload runs on the
 * long call transport; Cancel aborts it. A `201` opens the new build's log sheet through `onStarted`.
 */
export function DeployDialog({
  project,
  name,
  open,
  onOpenChange,
  opener,
  onStarted,
}: {
  project: string;
  name: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
  onStarted: (build: string) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [file, setFile] = useState<File | null>(null);
  const [live, setLive] = useState(true);
  const [fileError, setFileError] = useState<string | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [dragging, setDragging] = useState(false);
  const [started, setStarted] = useState(false);
  const controller = useRef<AbortController | null>(null);
  const input = useRef<HTMLInputElement>(null);

  const pick = (next: File | undefined) => {
    setProblem(null);
    if (!next) {
      return;
    }
    if (!archive.test(next.name)) {
      setFile(null);
      setFileError("Choose a .zip, .tar.gz or .tgz file.");
      return;
    }
    setFileError(null);
    setFile(next);
  };

  const reset = () => {
    setFile(null);
    setLive(true);
    setFileError(null);
    setProblem(null);
    setDragging(false);
  };

  const close = () => {
    if (busy) {
      controller.current?.abort();
      void client.invalidateQueries({ queryKey: functionKey(project, name) });
    }
    reset();
    onOpenChange(false);
  };

  const submit = async () => {
    if (!file) {
      setFileError("Choose the function's folder as an archive.");
      input.current?.focus();
      return;
    }
    const abort = new AbortController();
    controller.current = abort;
    setBusy(true);
    setProblem(null);
    try {
      const build = await uploadBuild(project, name, file, live, abort.signal);
      await client.invalidateQueries({ queryKey: functionKey(project, name) });
      reset();
      setStarted(true);
      onOpenChange(false);
      onStarted(build.id);
    } catch (error) {
      if (abort.signal.aborted) {
        return;
      }
      setProblem(error);
    } finally {
      setBusy(false);
      controller.current = null;
    }
  };

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => (next ? onOpenChange(true) : close())}
    >
      <DialogContent
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (started) {
            setStarted(false);
            return;
          }
          opener.current?.focus();
        }}
      >
        <DialogHeader>
          <DialogTitle>Deploy {name}</DialogTitle>
          <DialogDescription>
            Upload the function&apos;s folder as an archive. Orvano builds it on
            the function&apos;s runtime and shows the build log.
          </DialogDescription>
        </DialogHeader>
        <div className="flex flex-col gap-4">
          <div
            onDragOver={(event) => {
              event.preventDefault();
              setDragging(true);
            }}
            onDragLeave={() => setDragging(false)}
            onDrop={(event) => {
              event.preventDefault();
              setDragging(false);
              pick(event.dataTransfer.files[0]);
            }}
            className={cn(
              "flex flex-col items-center gap-3 rounded-lg border border-dashed px-4 py-8 text-center",
              dragging
                ? "border-brand bg-brand-subtle"
                : "border-border bg-surface-subtle",
              fileError && "border-danger",
            )}
          >
            {file ? (
              <FileArchive
                aria-hidden="true"
                className="size-6 text-ink-muted"
              />
            ) : (
              <Upload aria-hidden="true" className="size-6 text-ink-muted" />
            )}
            <p className="text-body text-ink">
              {file ? (
                <>
                  <span className="font-mono text-mono">{file.name}</span>{" "}
                  <span className="text-ink-muted">
                    ({bytesText(file.size)})
                  </span>
                </>
              ) : (
                "Drop a .zip, .tar.gz or .tgz here, or choose one."
              )}
            </p>
            <Label htmlFor={`${id}-file`} className="sr-only">
              Archive
            </Label>
            <input
              ref={input}
              id={`${id}-file`}
              type="file"
              accept=".zip,.tar.gz,.tgz,application/zip,application/gzip"
              className="sr-only"
              aria-invalid={fileError ? true : undefined}
              aria-describedby={`${id}-file-error`}
              disabled={busy}
              onChange={(event) => pick(event.target.files?.[0])}
            />
            <Button
              type="button"
              variant="secondary"
              disabled={busy}
              onClick={() => input.current?.click()}
            >
              {file ? "Choose another file" : "Choose a file"}
            </Button>
          </div>
          <p
            id={`${id}-file-error`}
            role="alert"
            className="text-small text-danger-ink empty:hidden"
          >
            {fileError}
          </p>
          <div className="flex items-start gap-2">
            <Checkbox
              id={`${id}-live`}
              checked={live}
              disabled={busy}
              onCheckedChange={(next) => setLive(next === true)}
              aria-describedby={`${id}-live-help`}
              className="mt-0.5"
            />
            <div className="flex flex-col gap-0.5">
              <Label htmlFor={`${id}-live`} className="text-body">
                Make it live when the build succeeds
              </Label>
              <p id={`${id}-live-help`} className="text-small text-ink-muted">
                Off keeps the current deployment; you can deploy the build
                later.
              </p>
            </div>
          </div>
          {busy && (
            <p
              role="status"
              className="flex items-center gap-2 text-small text-ink"
            >
              <Loader2 aria-hidden="true" className="size-4 animate-spin" />
              Uploading…
            </p>
          )}
          <ProblemAlert error={problem} />
        </div>
        <DialogFooter>
          <Button type="button" variant="secondary" onClick={close}>
            Cancel
          </Button>
          <Button type="button" disabled={busy} onClick={() => void submit()}>
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            Deploy
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
