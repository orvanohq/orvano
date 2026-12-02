"use client";

import { Badge } from "@/components/ui/badge";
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
import { useSession } from "@/auth/session";
import { ApiProblem, ApiUnreachable } from "@/lib/api/client";
import type { MemberBody } from "@/lib/api/types";

import { formatAgo, formatDate, roleLabels, useMembersQuery } from "./members";

/**
 * The member table (spec 0011, "Members page"): every member to every role. Admin controls arrive with the rest
 * of the page; here the role is a badge.
 */
export function MembersTable() {
  const session = useSession();
  const members = useMembersQuery();

  if (members.isPending) {
    return <MembersLoading />;
  }

  if (members.isError) {
    return (
      <LoadFailed error={members.error} retry={() => void members.refetch()} />
    );
  }

  const rows = members.data.pages.flatMap((page) => page.data);
  return (
    <div className="flex flex-col gap-3">
      <TableScroll label="Members">
        <Table>
          <caption className="sr-only">Members of this instance</caption>
          <TableHeader>
            <TableRow className="hover:bg-transparent">
              <TableHead scope="col">Name</TableHead>
              <TableHead scope="col">Email</TableHead>
              <TableHead scope="col">Role</TableHead>
              <TableHead scope="col">Joined</TableHead>
              <TableHead scope="col">Last active</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {rows.map((member) => (
              <MemberRow
                key={member.id}
                member={member}
                isYou={member.account_id === session?.account.id}
              />
            ))}
          </TableBody>
        </Table>
      </TableScroll>
      {members.hasNextPage && (
        <div>
          <Button
            variant="secondary"
            onClick={() => void members.fetchNextPage()}
            disabled={members.isFetchingNextPage}
          >
            {members.isFetchingNextPage ? "Loading…" : "Load more"}
          </Button>
        </div>
      )}
    </div>
  );
}

function MemberRow({ member, isYou }: { member: MemberBody; isYou: boolean }) {
  return (
    <TableRow>
      <TableCell>
        <span className="flex items-center gap-2">
          <span className="font-medium text-ink">
            {member.name ?? "A removed member"}
          </span>
          {isYou && <Badge variant="brand">You</Badge>}
        </span>
      </TableCell>
      <TableCell className="text-ink-muted">{member.email ?? "—"}</TableCell>
      <TableCell>
        <Badge variant={member.role === "admin" ? "brand" : "neutral"}>
          {roleLabels[member.role]}
        </Badge>
      </TableCell>
      <TableCell className="text-ink-muted">
        <time dateTime={member.created_at}>
          {formatDate(member.created_at)}
        </time>
      </TableCell>
      <TableCell className="text-ink-muted">
        {member.last_seen_at ? (
          <time dateTime={member.last_seen_at}>
            {formatAgo(member.last_seen_at)}
          </time>
        ) : (
          "Never"
        )}
      </TableCell>
    </TableRow>
  );
}

/** Skeleton rows while the first page loads. */
function MembersLoading() {
  return (
    <div
      aria-busy="true"
      aria-live="polite"
      className="flex flex-col gap-2 rounded-lg border border-border p-4"
    >
      <span className="sr-only">Loading members</span>
      {[0, 1, 2].map((row) => (
        <div
          key={row}
          aria-hidden="true"
          className="h-8 w-full animate-pulse rounded-md bg-surface-subtle"
        />
      ))}
    </div>
  );
}

/** The list failed: the problem's own words and what to do, with a retry. */
export function LoadFailed({
  error,
  retry,
}: {
  error: unknown;
  retry: () => void;
}) {
  const [title, body] =
    error instanceof ApiProblem
      ? [error.detail, error.hint]
      : error instanceof ApiUnreachable
        ? [
            "Could not reach Orvano",
            "Check that the server is running and your connection works.",
          ]
        : ["Something went wrong", "Try again."];
  return (
    <div
      role="alert"
      className="flex flex-col items-start gap-3 rounded-md border border-danger bg-danger-subtle p-4 text-body text-ink"
    >
      <div className="flex flex-col gap-1">
        <p className="font-semibold">{title}</p>
        {body && <p>{body}</p>}
      </div>
      <Button variant="secondary" onClick={retry}>
        Try again
      </Button>
    </div>
  );
}
