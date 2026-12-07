"use client";

import { useId } from "react";

import type { AccountEmailMessage } from "@orvano/management";

import { formatSentTime } from "@/auth-email/emails";
import { SendStatus } from "@/auth-email/recent-emails-section";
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

import { accountKindLabels, useAccountEmailsQuery } from "./account-emails";

/**
 * Instance settings, Email, Recent account emails (spec 0024, AC-19): invite links and console password resets,
 * newest first, with their status in words, the attempts, and the error under a failed or retrying row.
 */
export function RecentAccountEmailsSection() {
  const id = useId();
  const query = useAccountEmailsQuery();
  const rows = query.data?.pages.flatMap((page) => page.data) ?? [];

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Recent account emails"
      description="Invite links and password reset links this instance emailed in the last 31 days, newest first. They never show the link itself."
    >
      {query.isPending ? (
        <MembersLoading label="Loading recent account emails" />
      ) : query.isError ? (
        <LoadFailed error={query.error} retry={() => void query.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">No account emails yet.</p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Recent account emails">
            <Table>
              <caption className="sr-only">
                Recent account emails of this instance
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
                  <AccountEmailRows key={email.id} email={email} />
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

function AccountEmailRows({ email }: { email: AccountEmailMessage }) {
  const showError = email.error !== null && email.status !== "sent";
  return (
    <>
      <TableRow className={showError ? "border-b-0" : undefined}>
        <TableCell className="whitespace-nowrap text-ink-muted">
          <time dateTime={email.created_at}>
            {formatSentTime(email.created_at)}
          </time>
        </TableCell>
        <TableCell>{accountKindLabels[email.kind] ?? email.kind}</TableCell>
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
