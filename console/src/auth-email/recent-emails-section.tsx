"use client";

import { CircleCheck, CircleX, Clock } from "lucide-react";
import { useId } from "react";

import type { EmailMessage } from "@orvano/management";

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

import { formatSentTime, useEmailMessagesQuery } from "./emails";
import { kindLabels } from "./templates";

/**
 * Auth, Recent emails (spec 0017, AC-20): the project's auth emails, newest first, with their status in words and an
 * icon, the attempts, and the last SMTP error under a failed or retrying row. Records are kept 30 days.
 */
export function RecentEmailsSection({ project }: { project: string }) {
  const id = useId();
  const query = useEmailMessagesQuery(project);
  const rows = query.data?.pages.flatMap((page) => page.data) ?? [];

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Recent emails"
      description="The auth emails this project sent in the last 30 days, newest first. A failed email shows the SMTP server's answer."
    >
      {query.isPending ? (
        <MembersLoading label="Loading recent emails" />
      ) : query.isError ? (
        <LoadFailed error={query.error} retry={() => void query.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">
          No auth emails have been sent yet.
        </p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Recent emails">
            <Table>
              <caption className="sr-only">
                Recent auth emails of this project
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Time</TableHead>
                  <TableHead scope="col">Kind</TableHead>
                  <TableHead scope="col">To</TableHead>
                  <TableHead scope="col">Status</TableHead>
                  <TableHead scope="col">Attempts</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((email) => (
                  <EmailRows key={email.id} email={email} />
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

function EmailRows({ email }: { email: EmailMessage }) {
  const showError = email.error !== null && email.status !== "sent";
  return (
    <>
      <TableRow className={showError ? "border-b-0" : undefined}>
        <TableCell className="whitespace-nowrap text-ink-muted">
          <time dateTime={email.created_at}>
            {formatSentTime(email.created_at)}
          </time>
        </TableCell>
        <TableCell>{kindLabels[email.kind] ?? email.kind}</TableCell>
        <TableCell className="font-mono text-small break-all">
          {email.to}
        </TableCell>
        <TableCell>
          <SendStatus status={email.status} attempts={email.attempts} />
        </TableCell>
        <TableCell className="tabular-nums">{email.attempts}</TableCell>
      </TableRow>
      {showError && (
        <TableRow className="hover:bg-transparent">
          <TableCell colSpan={5} className="pt-0">
            <p className="text-small text-ink-muted">
              <span className="font-medium text-ink">
                {email.status === "failed" ? "Error: " : "Last error: "}
              </span>
              <code className="font-mono break-all">{email.error}</code>
            </p>
          </TableCell>
        </TableRow>
      )}
    </>
  );
}

/** An email's status in words with an icon: Sent, Failed, Queued or Retrying. */
export function SendStatus({
  status,
  attempts,
}: {
  status: string;
  attempts: number;
}) {
  if (status === "sent") {
    return (
      <span className="inline-flex items-center gap-1.5 text-ink">
        <CircleCheck aria-hidden="true" className="size-4 text-success" />
        Sent
      </span>
    );
  }
  if (status === "failed") {
    return (
      <span className="inline-flex items-center gap-1.5 text-ink">
        <CircleX aria-hidden="true" className="size-4 text-danger" />
        Failed
      </span>
    );
  }
  return (
    <span className="inline-flex items-center gap-1.5 text-ink">
      <Clock aria-hidden="true" className="size-4 text-ink-muted" />
      {attempts === 0 ? "Queued" : "Retrying"}
    </span>
  );
}
