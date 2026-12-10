"use client";

import { Check, Copy } from "lucide-react";
import { useEffect, useState } from "react";

import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";

/** The value a "Show full value" button opened, and where it sits. */
export type FullValue = { value: string; column: string; row: number };

type CopyState = "idle" | "copied" | "failed";

/**
 * One whole value (spec 0039, AC-21): wrapped and scrollable, with a "Copy" button that says "Copied" politely. The
 * caller gives focus back to the button that opened it through `onCloseAutoFocus`.
 */
export function ValueDialog({
  shown,
  onClose,
  onCloseAutoFocus,
}: {
  shown: FullValue | null;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  // The last value stays rendered while the dialog fades out.
  const [last, setLast] = useState<FullValue | null>(shown);
  if (shown !== null && shown !== last) {
    setLast(shown);
  }
  const [copy, setCopy] = useState<CopyState>("idle");

  useEffect(() => {
    if (copy === "idle") {
      return;
    }
    const timer = window.setTimeout(() => setCopy("idle"), 2000);
    return () => window.clearTimeout(timer);
  }, [copy]);

  const value = last?.value ?? "";

  return (
    <Dialog
      open={shown !== null}
      onOpenChange={(open) => {
        if (!open) {
          setCopy("idle");
          onClose();
        }
      }}
    >
      <DialogContent
        className="sm:max-w-2xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <DialogHeader>
          <DialogTitle>Full value</DialogTitle>
          <DialogDescription>
            Row {last?.row ?? ""}, column{" "}
            <span className="font-mono text-mono-small text-ink">
              {last?.column ?? ""}
            </span>
            .
          </DialogDescription>
        </DialogHeader>
        <div
          role="region"
          aria-label="Value"
          tabIndex={0}
          className="max-h-[50svh] overflow-auto rounded-md border border-border bg-surface-subtle p-3 outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
        >
          <pre className="font-mono text-mono-small break-words whitespace-pre-wrap text-ink">
            {value}
          </pre>
        </div>
        <DialogFooter className="items-center">
          <span role="status" aria-live="polite" className="sr-only">
            {copy === "copied"
              ? "Copied"
              : copy === "failed"
                ? "Copy failed"
                : ""}
          </span>
          <Button
            type="button"
            variant="secondary"
            onClick={async () => {
              try {
                await navigator.clipboard.writeText(value);
                setCopy("copied");
              } catch {
                setCopy("failed");
              }
            }}
          >
            {copy === "copied" ? (
              <Check aria-hidden="true" />
            ) : (
              <Copy aria-hidden="true" />
            )}
            Copy
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
