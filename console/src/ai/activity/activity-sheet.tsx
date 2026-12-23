import { hasRole, useRole } from "@/auth/roles";
import type { ReactNode } from "react";
import type { AgentActivity } from "@orvano/management";

import { DiffView } from "@/components/audit/diff-view";
import { ViaTag } from "@/components/audit/via-tag";
import { CopyButton } from "@/components/copy-button";
import { Button } from "@/components/ui/button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { When } from "@/components/when";
import { formatUtc } from "@/lib/time";
import { Link } from "@/router/navigation";
import { pages } from "@/router/pages";
import { projectHref } from "@/shell/project-id";

/**
 * One agent change in full (spec 0080, AC-14): when, which agent, how it came in, the tool, the target, the request
 * with Open in Logs, and the diff, which only developers and admins receive. It reads only the loaded page.
 */
export function ActivitySheet({
  project,
  entry,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  entry: AgentActivity | null;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  return (
    <Sheet open={entry !== null} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle>Agent activity</SheetTitle>
          <SheetDescription className="font-mono text-mono-small">
            {entry?.action ?? "One change an agent made"}
          </SheetDescription>
        </SheetHeader>
        {entry && <Details project={project} entry={entry} />}
      </SheetContent>
    </Sheet>
  );
}

function Details({
  project,
  entry,
}: {
  project: string;
  entry: AgentActivity;
}) {
  const seesDiffs = hasRole(useRole(), "developer");
  return (
    <div className="flex flex-col gap-6 overflow-y-auto px-4 pb-6">
      <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-3 pt-4 text-sm">
        <Row term="Time">
          <When value={entry.occurred_at} className="text-ink" />
          <span className="block text-caption text-ink-muted">
            {formatUtc(entry.occurred_at)}
          </span>
        </Row>
        <Row term="Agent">
          <span className="flex flex-wrap items-center gap-2">
            <span className="text-ink">
              {entry.agent.name ?? entry.agent.id}
            </span>
            <ViaTag mcpTool={entry.mcp_tool} />
          </span>
          <IdLine value={entry.agent.id} label="Copy agent token ID" />
        </Row>
        <Row term="MCP tool">
          {entry.mcp_tool ? (
            <span className="font-mono text-mono-small text-ink">
              {entry.mcp_tool}
            </span>
          ) : (
            <span className="text-ink-muted">
              None: the agent called the API itself
            </span>
          )}
        </Row>
        <Row term="Target">
          <span className="text-ink">{entry.target.type}</span>
          {entry.target.id && (
            <IdLine value={entry.target.id} label="Copy target ID" />
          )}
        </Row>
        <Row term="Request ID">
          {entry.request_id ? (
            <>
              <IdLine value={entry.request_id} label="Copy request ID" />
              <Link
                href={`${pages.logs.path}?${new URLSearchParams({ project, request_id: entry.request_id }).toString()}`}
                className="text-small font-medium text-ink underline"
              >
                Open in Logs
              </Link>
            </>
          ) : (
            <span className="text-ink-muted">None (made by a job)</span>
          )}
        </Row>
        <Row term="Event ID">
          <IdLine value={entry.id} label="Copy event ID" />
        </Row>
      </dl>

      {entry.diff ? (
        <DiffView diff={entry.diff} />
      ) : (
        <section className="flex flex-col gap-2">
          <h3 className="text-h3 text-ink">Changes</h3>
          <p className="text-body text-ink-muted">
            This change has no recorded diff.
            {!seesDiffs && " Only developers and admins see what changed."}
          </p>
        </section>
      )}

      {entry.action === "approval.requested" && (
        <div>
          <Button variant="secondary" asChild>
            <Link href={projectHref(pages.approvals.path, project)}>
              Open Approvals
            </Link>
          </Button>
        </div>
      )}
    </div>
  );
}

function Row({ term, children }: { term: string; children: ReactNode }) {
  return (
    <>
      <dt className="text-ink-muted">{term}</dt>
      <dd className="flex min-w-0 flex-col items-start gap-1">{children}</dd>
    </>
  );
}

function IdLine({ value, label }: { value: string; label: string }) {
  return (
    <span className="flex max-w-full min-w-0 items-center gap-1">
      <span
        className="truncate font-mono text-mono-small text-ink"
        title={value}
      >
        {value}
      </span>
      <CopyButton value={value} label={label} />
    </span>
  );
}
