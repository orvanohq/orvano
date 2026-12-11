"use client";

import { ChevronDown, Download, Link2, Loader2 } from "lucide-react";
import { useEffect, useId, useRef, useState } from "react";
import { OrvanoApiError } from "orvano";

import type { StoredFile } from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { Input } from "@/components/ui/input";

import { canUseClipboard, linkLifetimes, plainLinkOf, signLink } from "./files";

/** A failed sign in words: the problem's detail, or the instance's shorter longest link (AC-13). */
export function signProblem(error: unknown): string {
  if (error instanceof OrvanoApiError) {
    if (
      error.code === "request.validation_failed" &&
      error.errors.some((e) => e.field === "expires_in")
    ) {
      return "This instance's longest link is shorter. Pick a shorter time.";
    }
    return error.detail;
  }
  return "Could not reach Orvano. Try again.";
}

/** Download: signs a 60 second link and follows it; the server answers an attachment, so the page stays (AC-13). */
export async function downloadFile(
  project: string,
  bucket: string,
  file: Pick<StoredFile, "id">,
) {
  const { url } = await signLink(project, bucket, file.id, { expires_in: 60 });
  window.location.assign(url);
}

/** The Download button, busy while it signs; a failed sign shows its problem. */
export function DownloadButton({
  project,
  bucket,
  file,
}: {
  project: string;
  bucket: string;
  file: StoredFile;
}) {
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  return (
    <div className="flex flex-col gap-1">
      <Button
        variant="secondary"
        disabled={busy}
        aria-busy={busy || undefined}
        onClick={async () => {
          setBusy(true);
          setProblem(null);
          try {
            await downloadFile(project, bucket, file);
          } catch (error) {
            setProblem(signProblem(error));
          } finally {
            setBusy(false);
          }
        }}
      >
        {busy ? (
          <Loader2 aria-hidden="true" className="animate-spin" />
        ) : (
          <Download aria-hidden="true" />
        )}
        Download
      </Button>
      <p role="alert" className="text-small text-danger-ink empty:hidden">
        {problem}
      </p>
    </div>
  );
}

/**
 * Copy link (AC-13): a signed link for 1 hour, 1 day or 7 days, and in a public bucket the plain link. Where the
 * clipboard is not available the link shows in a read only, selected field to copy by hand.
 */
export function useCopyLink(project: string, bucket: string) {
  const [status, setStatus] = useState("");
  const [fallback, setFallback] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);

  useEffect(() => {
    if (!status) {
      return;
    }
    const timer = window.setTimeout(() => setStatus(""), 3000);
    return () => window.clearTimeout(timer);
  }, [status]);

  const copy = async (
    file: Pick<StoredFile, "id">,
    seconds: number,
    plain = false,
  ) => {
    setProblem(null);
    try {
      const { url } = await signLink(project, bucket, file.id, {
        expires_in: seconds,
      });
      const link = plain ? plainLinkOf(url) : url;
      if (canUseClipboard()) {
        try {
          await navigator.clipboard.writeText(link);
          setStatus(plain ? "Public link copied" : "Link copied");
          return;
        } catch {
          // Refused by the browser: show it to copy by hand.
        }
      }
      setFallback(link);
    } catch (error) {
      setProblem(signProblem(error));
    }
  };

  const view = (
    <>
      <span role="status" aria-live="polite" className="sr-only">
        {status}
      </span>
      <p role="alert" className="text-small text-danger-ink empty:hidden">
        {problem}
      </p>
      <LinkDialog link={fallback} onClose={() => setFallback(null)} />
    </>
  );
  return { copy, view };
}

/** The Copy link menu button of the file sheet. */
export function CopyLinkMenu({
  project,
  bucket,
  file,
  publicBucket,
}: {
  project: string;
  bucket: string;
  file: StoredFile;
  publicBucket: boolean;
}) {
  const { copy, view } = useCopyLink(project, bucket);
  return (
    <div className="flex flex-col gap-1">
      <DropdownMenu>
        <DropdownMenuTrigger asChild>
          <Button variant="secondary">
            <Link2 aria-hidden="true" />
            Copy link
            <ChevronDown aria-hidden="true" />
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="start">
          {linkLifetimes.map((choice) => (
            <DropdownMenuItem
              key={choice.seconds}
              onSelect={() => void copy(file, choice.seconds)}
            >
              Link for {choice.label}
            </DropdownMenuItem>
          ))}
          {publicBucket && (
            <>
              <DropdownMenuSeparator />
              <DropdownMenuItem onSelect={() => void copy(file, 60, true)}>
                Copy public link
              </DropdownMenuItem>
            </>
          )}
        </DropdownMenuContent>
      </DropdownMenu>
      {view}
    </div>
  );
}

/** The link to copy by hand, selected, where the clipboard is not available. */
export function LinkDialog({
  link,
  onClose,
}: {
  link: string | null;
  onClose: () => void;
}) {
  const id = useId();
  const field = useRef<HTMLInputElement>(null);
  return (
    <Dialog open={link !== null} onOpenChange={(open) => !open && onClose()}>
      <DialogContent
        onOpenAutoFocus={(event) => {
          event.preventDefault();
          field.current?.focus();
          field.current?.select();
        }}
      >
        <DialogHeader>
          <DialogTitle>Copy the link</DialogTitle>
          <DialogDescription>
            This page cannot use the clipboard here. The link is selected: copy
            it with your keyboard.
          </DialogDescription>
        </DialogHeader>
        <label htmlFor={`${id}-link`} className="sr-only">
          Link
        </label>
        <Input
          ref={field}
          id={`${id}-link`}
          readOnly
          value={link ?? ""}
          className="font-mono"
          onFocus={(event) => event.currentTarget.select()}
        />
        <DialogFooter>
          <Button variant="secondary" onClick={onClose}>
            Done
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
