"use client";

import { CircleCheck, Clock, Send } from "lucide-react";
import { useId } from "react";

import type { EmailSend } from "@orvano/management";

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
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { SettingsSection } from "@/project-settings/settings-section";

import {
  formatTime,
  sendStatusLabels,
  useSendsQuery,
  usersText,
} from "./sends";

/**
 * Send, Recent sends (spec 0054, AC-17, AC-27): the project's sends, newest first, with who they went to, the status
 * in words and an icon, and the recipient counts. Every role reads it.
 */
export function RecentSends({ project }: { project: string }) {
  const id = useId();
  const query = useSendsQuery(project);
  const rows = query.data?.pages.flatMap((page) => page.data) ?? [];

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Recent sends"
      description="Emails sent from the console, a server key or a function, newest first. Counts follow each send as its messages go out."
    >
      {query.isPending ? (
        <MembersLoading label="Loading recent sends" />
      ) : query.isError ? (
        <LoadFailed error={query.error} retry={() => void query.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">No email has been sent yet.</p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Recent sends">
            <Table>
              <caption className="sr-only">
                Recent sends of this project
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Time</TableHead>
                  <TableHead scope="col">To</TableHead>
                  <TableHead scope="col">Subject</TableHead>
                  <TableHead scope="col">Status</TableHead>
                  <TableHead scope="col">Recipients</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((send) => (
                  <SendRows key={send.id} send={send} />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {query.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={query.isFetchingNextPage}
                onClick={() => void query.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </div>
      )}
    </SettingsSection>
  );
}

function SendRows({ send }: { send: EmailSend }) {
  return (
    <>
      <TableRow className={send.error ? "border-b-0" : undefined}>
        <TableCell className="whitespace-nowrap text-ink-muted">
          <time dateTime={send.created_at}>{formatTime(send.created_at)}</time>
        </TableCell>
        <TableCell>{audienceText(send)}</TableCell>
        <TableCell className="max-w-64 truncate" title={send.subject}>
          {send.subject}
        </TableCell>
        <TableCell>
          <SendStatus status={send.status} />
        </TableCell>
        <TableCell>
          <RecipientCounts send={send} />
        </TableCell>
      </TableRow>
      {send.error && (
        <TableRow className="hover:bg-transparent">
          <TableCell colSpan={5} className="pt-0">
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

/** A send's status in words with an icon: Queued, Sending or Done. */
export function SendStatus({ status }: { status: string }) {
  const Icon =
    status === "done" ? CircleCheck : status === "sending" ? Send : Clock;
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
