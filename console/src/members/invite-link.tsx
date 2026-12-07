"use client";

import { Check, Copy, Mail } from "lucide-react";
import { useId, useState } from "react";
import type { InvitationCreated } from "@orvano/management";

import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";

import { formatDate, roleLabels } from "./members";

/** Whether the link was emailed too (spec 0024, AC-17); nothing when the admin chose not to. */
function emailLine(invitation: InvitationCreated): string | null {
  if (invitation.email_delivery) {
    return `We emailed this link to ${invitation.email}.`;
  }
  return invitation.email_skipped === "smtp_not_configured"
    ? "Email isn't set up, so share the link yourself."
    : null;
}

/**
 * The invite link, shown once (spec 0011, "Invite dialog"): a read only field, a copy button that announces
 * "Copied", the expiry, and what holding the link allows.
 */
export function InviteLink({ invitation }: { invitation: InvitationCreated }) {
  const id = useId();
  const [copied, setCopied] = useState(false);
  const link = invitation.accept_url ?? "";
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(link);
      setCopied(true);
    } catch {
      // No clipboard (an insecure page): the field is selected so the person can copy it by hand.
      (
        document.getElementById(`${id}-link`) as HTMLInputElement | null
      )?.select();
    }
  };

  return (
    <div className="flex flex-col gap-3">
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-link`}>Invite link for {invitation.email}</Label>
        <div className="flex gap-2">
          <Input
            id={`${id}-link`}
            value={link}
            readOnly
            onFocus={(event) => event.currentTarget.select()}
            className="font-mono text-mono-small"
          />
          <Button onClick={() => void copy()} variant="secondary">
            {copied ? (
              <Check aria-hidden="true" />
            ) : (
              <Copy aria-hidden="true" />
            )}
            Copy link
          </Button>
        </div>
        <p
          role="status"
          aria-live="polite"
          className="text-small text-ink-muted"
        >
          {copied ? "Copied" : ""}
        </p>
      </div>
      {emailLine(invitation) && (
        <p className="flex items-center gap-2 text-small text-ink">
          <Mail aria-hidden="true" className="size-4 shrink-0" />
          {emailLine(invitation)}
        </p>
      )}
      <p className="text-small text-ink-muted">
        Works until{" "}
        <time dateTime={invitation.expires_at}>
          {formatDate(invitation.expires_at)}
        </time>
        .
      </p>
      <div
        role="note"
        className="flex flex-col gap-1 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
      >
        <p>
          This link is shown once. Anyone who has it can join as{" "}
          {roleLabels[invitation.role].toLowerCase()} until it is used or
          expires.
        </p>
        {invitation.replaced && (
          <p>The earlier link for this email no longer works.</p>
        )}
      </div>
    </div>
  );
}
