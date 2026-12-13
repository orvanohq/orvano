"use client";

import { Sparkles } from "lucide-react";
import { useId, useRef, useState } from "react";
import type { Approval } from "@orvano/management";

import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { ActionAlert, type ActionProblem } from "@/members/action-alert";

import {
  agentCanRun,
  consequence,
  exactTime,
  issuerText,
  relativeTime,
  viaText,
} from "./approvals";
import { ApproveDialog, RejectDialog } from "./decision-dialogs";

/**
 * One pending approval (spec 0061, AC-18), as the mockup draws it: the amber header with the agent, its issuer, how it
 * asked and when; the title; the agent's reason, labelled as the agent's words; the preview; the consequence; and for a
 * developer or admin Reject and Approve change. A decision's failure shows in the card's own alert region.
 */
export function ApprovalCard({
  approval,
  canDecide,
  problem,
  onApprove,
  onReject,
  onGone,
}: {
  approval: Approval;
  canDecide: boolean;
  problem: ActionProblem | null;
  onApprove: () => Promise<void>;
  onReject: (note: string) => Promise<void>;
  /** Where focus goes when a dialog closes and the card is gone (it was decided). */
  onGone: () => void;
}) {
  const id = useId();
  const approveButton = useRef<HTMLButtonElement>(null);
  const rejectButton = useRef<HTMLButtonElement>(null);
  const [dialog, setDialog] = useState<"approve" | "reject" | null>(null);
  const opened = useRef<"approve" | "reject">("reject");
  const live = agentCanRun(approval);
  const { badge, line } = consequence(approval);

  // Focus goes back to the button that opened the dialog, or to the page heading once the card is gone (WCAG 2.4.3).
  const returnFocus = (event: Event) => {
    event.preventDefault();
    const target =
      opened.current === "approve"
        ? approveButton.current
        : rejectButton.current;
    if (target && target.isConnected) {
      target.focus();
    } else {
      onGone();
    }
  };

  return (
    <article
      aria-labelledby={`${id}-title`}
      className="overflow-hidden rounded-lg border border-border bg-surface"
    >
      <div className="flex flex-wrap items-center gap-2 bg-warning-subtle px-4 py-2.5 text-small text-ink">
        <Sparkles aria-hidden="true" className="size-4 shrink-0" />
        <span className="font-medium">Pending approval</span>
        <span aria-hidden="true">·</span>
        <span>
          {approval.agent.name} · {issuerText(approval)}
        </span>
        <Badge className="bg-surface text-ink">{viaText(approval.via)}</Badge>
        <time
          dateTime={approval.created_at}
          title={exactTime(approval.created_at)}
          className="ml-auto"
        >
          {relativeTime(approval.created_at)}
        </time>
      </div>
      <div className="flex flex-col gap-3 p-4">
        <h2 id={`${id}-title`} className="text-body font-semibold text-ink">
          {approval.title}
        </h2>
        {approval.reason && (
          <div className="flex flex-col gap-0.5">
            <p className="text-xs font-medium text-ink-muted">
              Reason given by the agent
            </p>
            <p className="text-body whitespace-pre-line text-ink-muted">
              {approval.reason}
            </p>
          </div>
        )}
        {approval.kind === "migration" ? (
          <pre
            aria-label="What it runs"
            tabIndex={0}
            className="overflow-x-auto rounded-md bg-surface-subtle p-3 font-mono text-mono-small text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
          >
            {approval.preview.lines.join("\n")}
          </pre>
        ) : (
          <ul
            aria-label="What it runs"
            className="flex flex-col gap-1 text-body text-ink"
          >
            {approval.preview.lines.map((line) => (
              <li key={line}>{line}</li>
            ))}
          </ul>
        )}
        {approval.preview.warnings.length > 0 && (
          <ul className="list-disc pl-5 text-small text-ink-muted">
            {approval.preview.warnings.map((warning) => (
              <li key={warning}>{warning}</li>
            ))}
          </ul>
        )}
        {!live && (
          <p className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
            This agent&apos;s token has ended, so this change can no longer run.
            Reject it.
          </p>
        )}
        <div className="flex flex-wrap items-center gap-2">
          <Badge variant={approval.preview.destructive ? "danger" : "warning"}>
            {badge}
          </Badge>
          <span className="text-small text-ink-muted">{line}</span>
          <span className="text-small text-ink-muted">
            Expires{" "}
            <time
              dateTime={approval.expires_at}
              title={exactTime(approval.expires_at)}
            >
              {relativeTime(approval.expires_at)}
            </time>
            .
          </span>
          {canDecide && (
            <div className="ml-auto flex items-center gap-2">
              <Button
                ref={rejectButton}
                variant="secondary"
                onClick={() => {
                  opened.current = "reject";
                  setDialog("reject");
                }}
              >
                Reject
              </Button>
              {live && (
                <Button
                  ref={approveButton}
                  onClick={() => {
                    opened.current = "approve";
                    setDialog("approve");
                  }}
                >
                  Approve change
                </Button>
              )}
            </div>
          )}
        </div>
        <ActionAlert problem={problem} />
      </div>
      <ApproveDialog
        approval={approval}
        open={dialog === "approve"}
        onOpenChange={(open) => setDialog(open ? "approve" : null)}
        onConfirm={onApprove}
        onCloseAutoFocus={returnFocus}
      />
      <RejectDialog
        open={dialog === "reject"}
        onOpenChange={(open) => setDialog(open ? "reject" : null)}
        onConfirm={onReject}
        onCloseAutoFocus={returnFocus}
      />
    </article>
  );
}
