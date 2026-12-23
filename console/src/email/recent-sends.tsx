import { Send as SendIcon } from "lucide-react";
import { EmptyState } from "@/components/states/empty-state";
import { LoadMore } from "@/components/load-more";
import { useQueryClient } from "@tanstack/react-query";
import { Ban, CalendarClock, CircleCheck, Clock, Send } from "lucide-react";
import { Link } from "@/router/navigation";
import { useId, useRef, useState } from "react";

import type { EmailSend } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { emailNav } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

import {
  cancelSend,
  sendsKey,
  sendStatusLabels,
  useSendsQuery,
  usersText,
} from "./sends";
import { When } from "@/components/when";
import { formatDate } from "@/lib/time";

/**
 * Send, Recent sends (spec 0054, AC-17, AC-27; spec 0056, AC-20): the project's sends, newest first, with who they went
 * to, when they go out, the status in words and an icon, the recipient counts and "View log"; a confirmed Cancel on
 * scheduled sends for developers and admins. Every role reads it.
 */
export function RecentSends({ project }: { project: string }) {
  const id = useId();
  const client = useQueryClient();
  const canCancel = hasRole(useRole(), "developer");
  const query = useSendsQuery(project);
  const rows = query.data?.pages.flatMap((page) => page.data) ?? [];
  const [canceling, setCanceling] = useState<EmailSend | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  // The Cancel button that opened the confirm, to give focus back to when it closes (WCAG 2.4.3).
  const opener = useRef<HTMLElement | null>(null);
  const heading = useRef<HTMLDivElement>(null);

  const cancel = async (send: EmailSend) => {
    setProblem(null);
    try {
      await cancelSend(project, send.id);
    } catch (error) {
      setProblem(problemOf(error));
    }
    await client.invalidateQueries({ queryKey: sendsKey(project) });
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Recent sends"
      description="Emails sent from the console, a server key or a function, newest first. Counts follow each send as its messages go out."
    >
      {query.isPending ? (
        <TableSkeleton label="Loading recent sends" />
      ) : loadFailed(query) ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : rows.length === 0 ? (
        <EmptyState icon={SendIcon} title="No sends yet">
          Emails sent from here, by a server key or by a function show here.
        </EmptyState>
      ) : (
        <div
          ref={heading}
          tabIndex={-1}
          className="flex flex-col gap-3 outline-none"
        >
          <ActionAlert problem={problem} />
          <TableScroll label="Recent sends">
            <Table>
              <caption className="sr-only">
                Recent sends of this project
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Made</TableHead>
                  <TableHead scope="col">Goes out</TableHead>
                  <TableHead scope="col">To</TableHead>
                  <TableHead scope="col">Subject</TableHead>
                  <TableHead scope="col">Status</TableHead>
                  <TableHead scope="col">Recipients</TableHead>
                  <TableHead scope="col">
                    <span className="sr-only">Actions</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((send) => (
                  <SendRows
                    key={send.id}
                    project={project}
                    send={send}
                    onCancel={
                      canCancel && send.status === "scheduled"
                        ? (button) => {
                            opener.current = button;
                            setCanceling(send);
                          }
                        : null
                    }
                  />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          <LoadMore query={query} />
        </div>
      )}
      {canCancel && (
        <ConfirmDialog
          open={canceling !== null}
          onOpenChange={(open) => !open && setCanceling(null)}
          title="Cancel this send?"
          description={
            canceling
              ? `"${canceling.subject}" to ${audienceText(canceling)} does not go out on ${formatDate(canceling.send_at)}. A canceled send cannot be scheduled again; make a new one instead.`
              : ""
          }
          action="Cancel send"
          cancelLabel="Keep it"
          destructive
          onConfirm={async () => {
            if (canceling) {
              await cancel(canceling);
            }
          }}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            const target = opener.current;
            opener.current = null;
            if (target?.isConnected) {
              target.focus();
            } else {
              heading.current?.focus();
            }
          }}
        />
      )}
    </SettingsSection>
  );
}

function SendRows({
  project,
  send,
  onCancel,
}: {
  project: string;
  send: EmailSend;
  onCancel: ((button: HTMLElement) => void) | null;
}) {
  return (
    <>
      <TableRow className={send.error ? "border-b-0" : undefined}>
        <TableCell className="whitespace-nowrap text-ink-muted">
          <When value={send.created_at} />
        </TableCell>
        <TableCell className="whitespace-nowrap text-ink-muted">
          <When value={send.send_at} />
        </TableCell>
        <TableCell>{audienceText(send)}</TableCell>
        <TableCell className="max-w-64" title={send.subject}>
          <span className="block truncate">{send.subject}</span>
          {send.template && (
            <span className="block text-small text-ink-muted">
              Template <span className="font-mono">{send.template}</span>
            </span>
          )}
        </TableCell>
        <TableCell>
          <SendStatus status={send.status} />
        </TableCell>
        <TableCell>
          <RecipientCounts send={send} />
        </TableCell>
        <TableCell>
          <span className="flex justify-end gap-1">
            <Button variant="ghost" size="sm" asChild>
              <Link
                href={`${projectHref(emailNav.log.route, project)}&send_id=${encodeURIComponent(send.id)}`}
                aria-label={`View log of ${send.subject}`}
              >
                View log
              </Link>
            </Button>
            {onCancel && (
              <Button
                variant="ghost"
                size="sm"
                aria-label={`Cancel ${send.subject}`}
                onClick={(event) => onCancel(event.currentTarget)}
              >
                Cancel
              </Button>
            )}
          </span>
        </TableCell>
      </TableRow>
      {send.error && (
        <TableRow className="hover:bg-transparent">
          <TableCell colSpan={7} className="pt-0">
            <p className="text-small text-ink-muted">
              <span className="font-medium text-ink">Error: </span>
              {send.error}
            </p>
          </TableCell>
        </TableRow>
      )}
    </>
  );
}

/** Who a send went to: "Topic news" or "3 users". */
export function audienceText(send: EmailSend): string {
  return send.topic !== null
    ? `Topic ${send.topic}`
    : usersText(send.user_ids?.length ?? 0);
}

/** A send's status in words with an icon: Scheduled, Queued, Sending, Done or Canceled. */
export function SendStatus({ status }: { status: string }) {
  const Icon =
    status === "done"
      ? CircleCheck
      : status === "sending"
        ? Send
        : status === "scheduled"
          ? CalendarClock
          : status === "canceled"
            ? Ban
            : Clock;
  return (
    <span className="inline-flex items-center gap-1.5 whitespace-nowrap text-ink">
      <Icon
        aria-hidden="true"
        className={
          status === "done" ? "size-4 text-success" : "size-4 text-ink-muted"
        }
      />
      {sendStatusLabels[status] ?? status}
    </span>
  );
}

/** The five counts of a send (AC-10), as a list of words and numbers. */
export function RecipientCounts({ send }: { send: EmailSend }) {
  const r = send.recipients;
  const counts: [string, number][] = [
    ["estimated", r.estimated],
    ["sent", r.sent],
    ["queued", r.queued],
    ["failed", r.failed],
    ["skipped", r.skipped],
  ];
  return (
    <ul className="flex flex-wrap gap-x-3 gap-y-0.5 text-small whitespace-nowrap text-ink-muted">
      {counts.map(([label, value]) => (
        <li key={label}>
          <span className="font-medium text-ink tabular-nums">
            {value.toLocaleString("en-US")}
          </span>{" "}
          {label}
        </li>
      ))}
    </ul>
  );
}
