import { viaText } from "./approvals";
import { Badge } from "@/components/ui/badge";
import { LoadMore } from "@/components/load-more";
import { useId } from "react";

import { StatusDot } from "@/components/status-dot";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";

import { decisionLabels, useApprovalsQuery } from "./approvals";
import { When } from "@/components/when";

/**
 * "Recent decisions" (spec 0061, AC-18): the `decided` list as a table of Change, Agent, Decision (a dot and the word),
 * By and When, newest decision first, with "Load more".
 */
export function RecentDecisions({ project }: { project: string }) {
  const id = useId();
  const decided = useApprovalsQuery(project, "decided");
  const rows = decided.data?.pages.flatMap((page) => page.data) ?? [];

  return (
    <section aria-labelledby={`${id}-title`} className="flex flex-col gap-2">
      <h2 id={`${id}-title`} className="text-h2 text-ink">
        Recent decisions
      </h2>
      {decided.isPending ? (
        <TableSkeleton label="Loading recent decisions" />
      ) : loadFailed(decided) ? (
        <LoadError error={decided.error} retry={() => void decided.refetch()} />
      ) : rows.length === 0 ? (
        <p className="rounded-md border border-border bg-surface p-4 text-body text-ink-muted">
          No decisions yet. Approved, rejected, voided and expired requests show
          here.
        </p>
      ) : (
        <>
          <TableScroll label="Recent decisions">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Change</TableHead>
                  <TableHead>Agent</TableHead>
                  <TableHead>Decision</TableHead>
                  <TableHead>By</TableHead>
                  <TableHead>When</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((approval) => {
                  const decision = decisionLabels[approval.status] ?? {
                    word: approval.status,
                    status: "warning" as const,
                  };
                  const at = approval.decided_at ?? approval.expires_at;
                  return (
                    <TableRow key={approval.id}>
                      <TableCell>
                        {approval.title}
                        {approval.note && (
                          <span className="block text-small text-ink-muted">
                            Note: {approval.note}
                          </span>
                        )}
                      </TableCell>
                      <TableCell className="text-ink-muted">
                        <span className="flex flex-wrap items-center gap-2">
                          {approval.agent.name}
                          <Badge variant="neutral">
                            {viaText(approval.via)}
                          </Badge>
                        </span>
                      </TableCell>
                      <TableCell>
                        <StatusDot status={decision.status}>
                          {decision.word}
                        </StatusDot>
                      </TableCell>
                      <TableCell className="text-ink-muted">
                        {approval.decided_by
                          ? (approval.decided_by.name ?? "A member")
                          : "Orvano"}
                      </TableCell>
                      <TableCell className="text-ink-muted">
                        <When value={at} />
                      </TableCell>
                    </TableRow>
                  );
                })}
              </TableBody>
            </Table>
          </TableScroll>
          <LoadMore query={decided} />
        </>
      )}
    </section>
  );
}
