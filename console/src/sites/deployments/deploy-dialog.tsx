import { useQueryClient } from "@tanstack/react-query";
import { FileArchive, Loader2, Upload } from "lucide-react";
import { useId, useRef, useState, type RefObject } from "react";

import type { Site, SiteDeployment } from "@orvano/management";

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
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { ProblemAlert } from "@/functions/problem-alert";
import { cn } from "@/lib/utils";

import { bytesText, siteKey, sitesKey, uploadDeployment } from "../sites";

/** The archive types the server reads (spec 0076, AC-4). */
const archive = /\.(zip|tar\.gz|tgz)$/i;

/** The fallback a single page app sends. */
const spaFallback = "index.html";

/**
 * Deploy (spec 0090, AC-4): one `.zip`, `.tar.gz` or `.tgz`, whether it goes to production, and for a static site its
 * fallback file. The upload runs on the long call transport; Cancel aborts it and the list reads again. A `201` hands
 * the new deployment to `onDeployed`.
 */
export function DeployDialog({
  project,
  site,
  open,
  onOpenChange,
  opener,
  onDeployed,
}: {
  project: string;
  site: Site;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
  onDeployed: (deployment: SiteDeployment, promote: boolean) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const isStatic = site.framework !== "nextjs";
  const [file, setFile] = useState<File | null>(null);
  const [promote, setPromote] = useState(false);
  const [spa, setSpa] = useState(false);
  const [other, setOther] = useState(false);
  const [fallback, setFallback] = useState("");
  const [fileError, setFileError] = useState<string | null>(null);
  const [fallbackError, setFallbackError] = useState<string | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [dragging, setDragging] = useState(false);
  const [done, setDone] = useState(false);
  const controller = useRef<AbortController | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const fallbackInput = useRef<HTMLInputElement>(null);

  const refresh = () =>
    Promise.all([
      client.invalidateQueries({ queryKey: siteKey(project, site.name) }),
      client.invalidateQueries({ queryKey: sitesKey(project) }),
    ]);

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
    setPromote(false);
    setSpa(false);
    setOther(false);
    setFallback("");
    setFileError(null);
    setFallbackError(null);
    setProblem(null);
    setDragging(false);
  };

  const close = () => {
    if (busy) {
      controller.current?.abort();
      void refresh();
    }
    reset();
    onOpenChange(false);
  };

  const submit = async () => {
    if (!file) {
      setFileError(
        isStatic
          ? "Choose the built output folder as an archive."
          : "Choose the app's source folder as an archive.",
      );
      input.current?.focus();
      return;
    }
    const chosen = !isStatic
      ? null
      : other
        ? fallback.trim()
        : spa
          ? spaFallback
          : null;
    if (other && !chosen) {
      setFallbackError("Enter the fallback file's path, or clear the box.");
      fallbackInput.current?.focus();
      return;
    }
    const abort = new AbortController();
    controller.current = abort;
    setBusy(true);
    setProblem(null);
    setFallbackError(null);
    try {
      const deployment = await uploadDeployment(
        project,
        site.name,
        file,
        { promote, fallback: chosen },
        abort.signal,
      );
      await refresh();
      const promoted = promote;
      reset();
      setDone(true);
      onOpenChange(false);
      onDeployed(deployment, promoted);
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
          if (done) {
            setDone(false);
            return;
          }
          opener.current?.focus();
        }}
      >
        <DialogHeader>
          <DialogTitle>Deploy {site.name}</DialogTitle>
          <DialogDescription>
            {isStatic ? (
              <>Upload the built output folder as an archive.</>
            ) : (
              <>
                Upload the app&apos;s source folder, with{" "}
                <code className="font-mono text-mono-small">
                  output: &apos;standalone&apos;
                </code>
                , as an archive. Orvano builds it and shows the build log.
              </>
            )}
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
              id={`${id}-promote`}
              checked={promote}
              disabled={busy}
              onCheckedChange={(next) => setPromote(next === true)}
              aria-describedby={`${id}-promote-help`}
              className="mt-0.5"
            />
            <div className="flex flex-col gap-0.5">
              <Label htmlFor={`${id}-promote`} className="text-body">
                {isStatic
                  ? "Serve it on production"
                  : "Serve it on production when its build is ready"}
              </Label>
              <p
                id={`${id}-promote-help`}
                className="text-small text-ink-muted"
              >
                Off keeps production as it is; the deployment gets its own
                preview address, and you can promote it later.
              </p>
            </div>
          </div>
          {isStatic && (
            <>
              <div className="flex items-start gap-2">
                <Checkbox
                  id={`${id}-spa`}
                  checked={spa}
                  disabled={busy || other}
                  onCheckedChange={(next) => setSpa(next === true)}
                  aria-describedby={`${id}-spa-help`}
                  className="mt-0.5"
                />
                <div className="flex flex-col gap-0.5">
                  <Label htmlFor={`${id}-spa`} className="text-body">
                    Single page app
                  </Label>
                  <p
                    id={`${id}-spa-help`}
                    className="text-small text-ink-muted"
                  >
                    Serves index.html for any path that has no file, so your
                    app&apos;s router handles it.
                  </p>
                </div>
              </div>
              <div className="flex items-start gap-2">
                <Checkbox
                  id={`${id}-other`}
                  checked={other}
                  disabled={busy}
                  onCheckedChange={(next) => {
                    setOther(next === true);
                    setFallbackError(null);
                  }}
                  className="mt-0.5"
                />
                <Label htmlFor={`${id}-other`} className="text-body">
                  Other fallback file
                </Label>
              </div>
              {other && (
                <div className="flex flex-col gap-1 pl-6">
                  <Label htmlFor={`${id}-fallback`}>Fallback file</Label>
                  <Input
                    ref={fallbackInput}
                    id={`${id}-fallback`}
                    value={fallback}
                    disabled={busy}
                    placeholder="404.html"
                    autoComplete="off"
                    spellCheck={false}
                    className="font-mono"
                    aria-invalid={fallbackError ? true : undefined}
                    aria-describedby={`${id}-fallback-error`}
                    onChange={(event) => setFallback(event.target.value)}
                  />
                  <p
                    id={`${id}-fallback-error`}
                    className="text-small text-danger-ink empty:hidden"
                  >
                    {fallbackError}
                  </p>
                </div>
              )}
            </>
          )}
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
