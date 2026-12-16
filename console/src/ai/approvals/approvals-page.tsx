import { useQueryClient } from "@tanstack/react-query";
import { ShieldCheck } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { Button } from "@/components/ui/button";
import { dbProjectKey } from "@/database/schema";
import { allSitesKey, domainsKey, sitesKey } from "@/sites/sites";
import { bucketsKey } from "@/storage/buckets";
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";

import { ApprovalCard } from "./approval-card";
import {
  approvalsCountKey,
  approvalsKey,
  approveApproval,
  rejectApproval,
  useApprovalsQuery,
} from "./approvals";
import { RecentDecisions } from "./recent-decisions";
import { AiHeader } from "@/ai/ai-header";
import { Page } from "@/components/page";
import { useGuardedProjectId } from "@/shell/project-guard";

/** `/console/project/ai/approvals/` (spec 0080, AC-8): the AI header and strip, then the Approvals tab. */
export function ApprovalsPage() {
  const project = useGuardedProjectId();
  return (
    <Page width="full">
      <AiHeader project={project} />
      <ApprovalsTab project={project} />
    </Page>
  );
}

/**
 * The AI area's Approvals tab, `/console/project/ai/approvals/` (spec 0061, AC-18; spec 0080, AC-8): the pending
 * approvals as cards under the `h2` "Pending approvals", then "Recent decisions". Developers and admins decide; viewers
 * read. A decision moves focus to the `h2`.
 */
export function ApprovalsTab({ project }: { project: string }) {
  const canDecide = hasRole(useRole(), "developer");
  const client = useQueryClient();
  const pending = useApprovalsQuery(project, "pending");
  const heading = useRef<HTMLHeadingElement>(null);
  // A decision's failure, by approval: shown in its card, or on the page once the card has left the list.
  const [problems, setProblems] = useState<
    Record<string, { title: string; problem: ActionProblem }>
  >({});
  const [announcement, setAnnouncement] = useState("");

  // An approve ran the change: read again what it changed (spec 0067: a bucket delete refreshes the buckets; spec
  // 0090, AC-17: a site delete refreshes the sites and the domains it detached; a migration or database delete
  // refreshes every database of the project, spec 0094).
  const changedBy = (kind: string): readonly (readonly string[])[] =>
    kind === "bucket_delete"
      ? [bucketsKey(project)]
      : kind === "site_delete"
        ? [sitesKey(project), allSitesKey(project), domainsKey(project)]
        : kind === "function_delete"
          ? []
          : [dbProjectKey(project)];

  const refresh = async (approvedKind: string | null) => {
    await Promise.all([
      client.invalidateQueries({ queryKey: approvalsKey(project) }),
      client.invalidateQueries({ queryKey: approvalsCountKey(project) }),
      ...(approvedKind === null
        ? []
        : changedBy(approvedKind).map((queryKey) =>
            client.invalidateQueries({ queryKey }),
          )),
    ]);
  };

  const decide = async (
    approval: { id: string; title: string; kind: string },
    run: () => Promise<unknown>,
    done: string,
    approving: boolean,
  ) => {
    setProblems((current) =>
      Object.fromEntries(
        Object.entries(current).filter(([id]) => id !== approval.id),
      ),
    );
    setAnnouncement("");
    try {
      await run();
      setAnnouncement(done);
      await refresh(approving ? approval.kind : null);
    } catch (error) {
      setProblems((current) => ({
        ...current,
        [approval.id]: { title: approval.title, problem: problemOf(error) },
      }));
      // A 409 means the approval moved on (decided, voided, expired or busy): read the lists again.
      if (error instanceof OrvanoApiError && error.status === 409) {
        await refresh(null);
      }
    }
  };

  const rows = pending.data?.pages.flatMap((page) => page.data) ?? [];
  const shown = new Set<string>(rows.map((approval) => approval.id));
  const orphaned = Object.entries(problems).filter(([id]) => !shown.has(id));

  return (
    <>
      <div className="flex flex-col gap-1">
        <h2
          ref={heading}
          tabIndex={-1}
          className="text-h2 text-ink outline-none"
        >
          Pending approvals
        </h2>
        <p className="text-body text-ink-muted">
          Changes agents asked for that drop data, delete something or change
          permission rules wait here until a person approves them.
        </p>
      </div>
      <p role="status" aria-live="polite" className="sr-only">
        {announcement}
      </p>
      {!canDecide && (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          Developers and admins can approve or reject these changes.
        </p>
      )}
      {orphaned.map(([id, { title, problem }]) => (
        <ActionAlert
          key={id}
          problem={{ title: `${title}: ${problem.title}`, body: problem.body }}
        />
      ))}
      {pending.isPending ? (
        <TableSkeleton label="Loading pending approvals" />
      ) : pending.isError ? (
        <LoadError error={pending.error} retry={() => void pending.refetch()} />
      ) : rows.length === 0 ? (
        <EmptyState icon={ShieldCheck} title="Nothing waits for approval">
          When an agent asks to make a change that drops data or changes
          permission rules, it waits here for a person.
        </EmptyState>
      ) : (
        <div className="flex flex-col gap-4">
          {rows.map((approval) => (
            <ApprovalCard
              key={approval.id}
              approval={approval}
              canDecide={canDecide}
              problem={problems[approval.id]?.problem ?? null}
              onApprove={() =>
                decide(
                  approval,
                  () => approveApproval(project, approval.id),
                  `Approved. ${approval.title} ran.`,
                  true,
                )
              }
              onReject={(note) =>
                decide(
                  approval,
                  () => rejectApproval(project, approval.id, note),
                  `Rejected. ${approval.title} did not run.`,
                  false,
                )
              }
              onGone={() => heading.current?.focus()}
            />
          ))}
          {pending.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={pending.isFetchingNextPage}
              onClick={() => void pending.fetchNextPage()}
            >
              Load more
            </Button>
          )}
        </div>
      )}
      <RecentDecisions project={project} />
    </>
  );
}
