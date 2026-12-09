"use client";

import { CheckCircle2, Loader2 } from "lucide-react";

import type { Migration } from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { waitInWords } from "@/lib/api/client";

import { ChangeLines, StrayWarnings } from "./change-lines";
import { allTyped, ConfirmNames } from "./confirm-names";
import { SqlBlock } from "./sql-block";
import type { ReviewOutcome } from "./use-migration-flow";

/**
 * The review dialog (spec 0034, AC-9 to AC-12): the plan's description, its changes with their warnings, the numbered
 * SQL, the names to type for a destructive plan, and Apply, Test run and Cancel. While a call runs, nothing else in it
 * can be pressed and Escape and the overlay do nothing.
 */
export function MigrationReview({
  open,
  plan,
  canPlanAgain,
  outcome,
  typed,
  onTypedChange,
  onApply,
  onTestRun,
  onPlanAgain,
  onCancel,
  onCloseAutoFocus,
}: {
  open: boolean;
  plan: Migration;
  canPlanAgain: boolean;
  outcome: ReviewOutcome;
  typed: string[];
  onTypedChange: (typed: string[]) => void;
  onApply: () => void;
  onTestRun: () => void;
  onPlanAgain: () => void;
  onCancel: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const busy = outcome.kind === "busy";
  const stale = outcome.kind === "stale";
  const confirmed = allTyped(plan.confirm, typed);
  const failedAt = outcome.kind === "failed" ? outcome.statement : null;

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (!next && !busy) {
          onCancel();
        }
      }}
    >
      <DialogContent
        className="max-w-3xl"
        showCloseButton={!busy}
        onCloseAutoFocus={onCloseAutoFocus}
        onEscapeKeyDown={(event) => busy && event.preventDefault()}
        onPointerDownOutside={(event) => busy && event.preventDefault()}
        onInteractOutside={(event) => busy && event.preventDefault()}
      >
        <DialogHeader>
          <DialogTitle>Review migration</DialogTitle>
          <DialogDescription>
            {plan.description ?? "No description"}. Nothing changes until you
            apply it.
          </DialogDescription>
        </DialogHeader>

        <section
          aria-labelledby="review-changes"
          className="flex flex-col gap-2"
        >
          <h3 id="review-changes" className="text-body-strong text-ink">
            Changes
          </h3>
          <ChangeLines operations={plan.operations} warnings={plan.warnings} />
          <StrayWarnings
            count={plan.operations.length}
            warnings={plan.warnings}
          />
        </section>

        <SqlBlock statements={plan.sql} failed={failedAt} />

        {plan.confirm.length > 0 && !stale && (
          <ConfirmNames
            names={plan.confirm}
            typed={typed}
            onChange={onTypedChange}
            disabled={busy}
          />
        )}

        <Outcome outcome={outcome} total={plan.sql.length} />

        <p className="text-small text-ink-muted">
          Test run applies the change and rolls it back, so nothing is kept. It
          takes the same locks on the tables as a real apply.
        </p>

        <DialogFooter className="flex-wrap gap-2">
          <Button
            type="button"
            variant="secondary"
            onClick={onCancel}
            disabled={busy}
          >
            Cancel
          </Button>
          {stale ? (
            canPlanAgain ? (
              <Button type="button" onClick={onPlanAgain} disabled={busy}>
                {busy && (
                  <Loader2 aria-hidden="true" className="animate-spin" />
                )}
                Plan again
              </Button>
            ) : null
          ) : (
            <>
              <Button
                type="button"
                variant="secondary"
                onClick={onTestRun}
                disabled={busy}
              >
                {busy && outcome.action === "test" && (
                  <Loader2 aria-hidden="true" className="animate-spin" />
                )}
                Test run
              </Button>
              <Button
                type="button"
                variant={plan.destructive ? "destructive" : "default"}
                onClick={onApply}
                disabled={busy || !confirmed}
              >
                {busy && outcome.action === "apply" && (
                  <Loader2 aria-hidden="true" className="animate-spin" />
                )}
                Apply
              </Button>
            </>
          )}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

/** The result of the last call, announced: a passed test run politely, a failure assertively. */
function Outcome({
  outcome,
  total,
}: {
  outcome: ReviewOutcome;
  total: number;
}) {
  const message = (() => {
    switch (outcome.kind) {
      case "test_passed":
        return null;
      case "failed": {
        const which =
          outcome.statement === null || outcome.statement >= total
            ? "A statement failed"
            : `Statement ${outcome.statement + 1} failed`;
        return {
          title: outcome.test
            ? `Test run failed. ${which}.`
            : `${which}. Nothing changed.`,
          body: (
            <>
              <span className="font-mono text-mono-small">{outcome.code}</span>{" "}
              {outcome.detail}
            </>
          ),
        };
      }
      case "stale":
        return {
          title: outcome.detail,
          body: "Plan it again to review the change against the schema as it is now.",
        };
      case "wait":
        return {
          title: "Another change is running on this schema.",
          body:
            outcome.seconds === null
              ? "Try again in a moment."
              : `Try again in ${waitInWords(outcome.seconds)}.`,
        };
      case "problem":
        return {
          title: outcome.title,
          body: (
            <>
              {outcome.body}
              {outcome.entries.length > 0 && (
                <ul className="mt-1 ml-4 list-disc">
                  {outcome.entries.map((e, i) => (
                    <li key={i}>{e.detail}</li>
                  ))}
                </ul>
              )}
            </>
          ),
        };
      default:
        return null;
    }
  })();

  return (
    <>
      <div role="status" aria-live="polite" className="empty:hidden">
        {outcome.kind === "test_passed" && (
          <p className="flex items-center gap-2 rounded-md border border-success bg-success-subtle p-3 text-small text-ink">
            <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
            Test run passed. Every statement ran and was rolled back.
          </p>
        )}
      </div>
      <div role="alert" aria-live="assertive" className="empty:hidden">
        {message && (
          <div className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
            <p className="font-semibold">{message.title}</p>
            <div>{message.body}</div>
          </div>
        )}
      </div>
    </>
  );
}
