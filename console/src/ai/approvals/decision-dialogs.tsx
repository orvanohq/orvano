"use client";

import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import type { Approval } from "@orvano/management";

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
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import { Textarea } from "@/components/ui/textarea";
import { ConfirmDialog } from "@/members/confirm-dialog";

import { approveQuestion, noteSchema } from "./approvals";

/** Approve asks first (AC-18): the facts the server built, never the agent's own words. */
export function ApproveDialog({
  approval,
  open,
  onOpenChange,
  onConfirm,
  onCloseAutoFocus,
}: {
  approval: Approval;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onConfirm: () => Promise<void>;
  onCloseAutoFocus: (event: Event) => void;
}) {
  return (
    <ConfirmDialog
      open={open}
      onOpenChange={onOpenChange}
      title="Apply this change now?"
      description={approveQuestion(approval)}
      action="Approve and apply"
      destructive={approval.preview.destructive}
      onConfirm={onConfirm}
      onCloseAutoFocus={onCloseAutoFocus}
    />
  );
}

/** Reject with an optional note the agent reads (AC-12, AC-18). The note follows the server's 500 character rule. */
export function RejectDialog({
  open,
  onOpenChange,
  onConfirm,
  onCloseAutoFocus,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onConfirm: (note: string) => Promise<void>;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const [note, setNote] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const change = (next: boolean) => {
    if (busy) {
      return;
    }
    if (!next) {
      setNote("");
      setError(null);
    }
    onOpenChange(next);
  };

  const submit = async () => {
    const parsed = noteSchema.safeParse(note);
    if (!parsed.success) {
      setError(parsed.error.issues[0]?.message ?? "Check the note.");
      document.getElementById(`${id}-note`)?.focus();
      return;
    }
    setBusy(true);
    try {
      await onConfirm(parsed.data);
    } finally {
      setBusy(false);
      setNote("");
      setError(null);
      onOpenChange(false);
    }
  };

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>Reject this change?</DialogTitle>
          <DialogDescription>
            Nothing runs and the plan stays as it is. The agent sees that you
            rejected it, and your note if you write one.
          </DialogDescription>
        </DialogHeader>
        <form
          noValidate
          onSubmit={(event) => {
            event.preventDefault();
            void submit();
          }}
          className="flex flex-col gap-4"
        >
          <Field data-invalid={error ? true : undefined}>
            <FieldLabel htmlFor={`${id}-note`}>
              Note for the agent (optional)
            </FieldLabel>
            <Textarea
              id={`${id}-note`}
              value={note}
              rows={3}
              onChange={(event) => {
                setNote(event.target.value);
                setError(null);
              }}
              aria-invalid={error ? true : undefined}
              aria-describedby={`${id}-help${error ? ` ${id}-error` : ""}`}
            />
            <FieldDescription id={`${id}-help`}>
              Up to 500 characters, for example what to do instead.
            </FieldDescription>
            <FieldError id={`${id}-error`}>{error}</FieldError>
          </Field>
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              onClick={() => change(false)}
              disabled={busy}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={busy}>
              {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
              Reject
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
