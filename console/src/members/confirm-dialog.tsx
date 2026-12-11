"use client";

import { Loader2 } from "lucide-react";
import { useState, type ReactNode } from "react";

import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";

/**
 * A yes or no question before a change (spec 0011, "Console role changes"): a title, what happens, Cancel and the
 * action. The action runs `onConfirm`; the dialog closes when it settles. Opened from state rather than a
 * `DialogTrigger`, a caller passes `onCloseAutoFocus` to give focus back to the control that opened it.
 */
export function ConfirmDialog({
  open,
  onOpenChange,
  title,
  description,
  action,
  cancelLabel = "Cancel",
  destructive = false,
  onConfirm,
  onCloseAutoFocus,
  children,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  title: string;
  description: ReactNode;
  action: string;
  /** The button that closes the dialog with nothing done; "Cancel" unless the action itself is a cancel. */
  cancelLabel?: string;
  destructive?: boolean;
  onConfirm: () => Promise<void>;
  onCloseAutoFocus?: (event: Event) => void;
  /** Controls between the question and the buttons, such as a checkbox that shapes the action. */
  children?: ReactNode;
}) {
  const [busy, setBusy] = useState(false);
  const run = async () => {
    setBusy(true);
    try {
      await onConfirm();
    } finally {
      setBusy(false);
      onOpenChange(false);
    }
  };

  return (
    <Dialog open={open} onOpenChange={(next) => !busy && onOpenChange(next)}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>{title}</DialogTitle>
          <DialogDescription>{description}</DialogDescription>
        </DialogHeader>
        {children}
        <DialogFooter>
          <Button
            variant="secondary"
            onClick={() => onOpenChange(false)}
            disabled={busy}
          >
            {cancelLabel}
          </Button>
          <Button
            variant={destructive ? "destructive" : "default"}
            onClick={() => void run()}
            disabled={busy}
          >
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            {action}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
