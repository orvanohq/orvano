"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";
import type { Member } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { sessionKey, signOut, useEndSession, useSession } from "@/auth/session";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import type { MemberRole } from "@/auth/roles";

import { problemOf, type ActionProblem } from "./action-alert";
import { ConfirmDialog } from "./confirm-dialog";
import { changeRole, removeMember } from "./invitations";
import {
  formatAgo,
  formatDate,
  membersKey,
  roleLabels,
  useMembersQuery,
} from "./members";

const roles: MemberRole[] = ["admin", "developer", "viewer"];

/** A change waiting for its confirm dialog. */
type Pending =
  | { kind: "role"; member: Member; role: MemberRole }
  | { kind: "remove"; member: Member };

/**
 * The member table (spec 0011, "Members page"): every member to every role. An admin also gets a role picker and
 * "Remove" per row; a change to another member's role is sent at once, a change to your own role and every removal
 * ask first. A failed change shows through `onProblem` and the row keeps its role.
 */
export function MembersTable({
  onProblem,
}: {
  onProblem: (problem: ActionProblem | null) => void;
}) {
  const session = useSession();
  const isAdmin = hasRole(useRole(), "admin");
  const members = useMembersQuery();
  const client = useQueryClient();
  const endSession = useEndSession();
  const [pending, setPending] = useState<Pending | null>(null);
  const [busy, setBusy] = useState<string | null>(null);

  const apply = async (member: Member, role: MemberRole) => {
    onProblem(null);
    setBusy(member.id);
    try {
      await changeRole(member.id, role);
      await client.invalidateQueries({ queryKey: membersKey });
      if (member.account_id === session?.account.id) {
        await client.invalidateQueries({ queryKey: sessionKey });
      }
    } catch (error) {
      onProblem(problemOf(error));
    } finally {
      setBusy(null);
    }
  };

  const remove = async (member: Member) => {
    onProblem(null);
    try {
      await removeMember(member.id);
      if (member.account_id === session?.account.id) {
        await signOut(false);
        endSession();
        return;
      }
      await client.invalidateQueries({ queryKey: membersKey });
    } catch (error) {
      onProblem(problemOf(error));
    }
  };

  if (members.isPending) {
    return <MembersLoading />;
  }

  if (members.isError) {
    return (
      <LoadFailed error={members.error} retry={() => void members.refetch()} />
    );
  }

  const rows = members.data.pages.flatMap((page) => page.data);
  const selfRemoval =
    pending?.kind === "remove" &&
    pending.member.account_id === session?.account.id;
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
              {isAdmin && (
                <TableHead scope="col">
                  <span className="sr-only">Actions</span>
                </TableHead>
              )}
            </TableRow>
          </TableHeader>
          <TableBody>
            {rows.map((member) => {
              const isYou = member.account_id === session?.account.id;
              const name = member.name ?? "A removed member";
              return (
                <TableRow key={member.id}>
                  <TableCell>
                    <span className="flex items-center gap-2">
                      <span className="font-medium text-ink">{name}</span>
                      {isYou && <Badge variant="brand">You</Badge>}
                    </span>
                  </TableCell>
                  <TableCell className="text-ink-muted">
                    {member.email ?? "—"}
                  </TableCell>
                  <TableCell>
                    {isAdmin ? (
                      <Select
                        value={member.role}
                        disabled={busy === member.id}
                        onValueChange={(value) => {
                          const role = value as MemberRole;
                          if (isYou) {
                            setPending({ kind: "role", member, role });
                          } else {
                            void apply(member, role);
                          }
                        }}
                      >
                        <SelectTrigger
                          size="sm"
                          aria-label={`Role of ${name}`}
                          className="w-32"
                        >
                          <SelectValue />
                        </SelectTrigger>
                        <SelectContent>
                          {roles.map((role) => (
                            <SelectItem key={role} value={role}>
                              {roleLabels[role]}
                            </SelectItem>
                          ))}
                        </SelectContent>
                      </Select>
                    ) : (
                      <Badge
                        variant={member.role === "admin" ? "brand" : "neutral"}
                      >
                        {roleLabels[member.role]}
                      </Badge>
                    )}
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
                  {isAdmin && (
                    <TableCell className="text-right">
                      <Button
                        variant="ghost"
                        size="sm"
                        aria-label={`Remove ${name}`}
                        onClick={() => setPending({ kind: "remove", member })}
                      >
                        Remove
                      </Button>
                    </TableCell>
                  )}
                </TableRow>
              );
            })}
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
      <ConfirmDialog
        open={pending?.kind === "role"}
        onOpenChange={(open) => !open && setPending(null)}
        title="Change your own role?"
        description={
          pending?.kind === "role"
            ? pending.member.role === "admin" && pending.role !== "admin"
              ? `You will lose access to members, invitations and instance settings as soon as you become a ${roleLabels[pending.role].toLowerCase()}. Your invitations are revoked.`
              : `You become a ${roleLabels[pending.role].toLowerCase()}.`
            : ""
        }
        action="Change my role"
        onConfirm={async () => {
          if (pending?.kind === "role") {
            await apply(pending.member, pending.role);
          }
        }}
      />
      <ConfirmDialog
        open={pending?.kind === "remove"}
        onOpenChange={(open) => !open && setPending(null)}
        title={
          selfRemoval
            ? "Remove yourself?"
            : `Remove ${pending?.member.name ?? "this member"}?`
        }
        description={
          selfRemoval
            ? "You will be signed out and lose access."
            : "They lose access at once and their account is deleted. Inviting them again makes a new account."
        }
        action={selfRemoval ? "Remove me" : "Remove"}
        destructive
        onConfirm={async () => {
          if (pending?.kind === "remove") {
            await remove(pending.member);
          }
        }}
      />
    </div>
  );
}

/** Skeleton rows while the first page loads. */
export function MembersLoading({
  label = "Loading members",
}: {
  label?: string;
}) {
  return (
    <div
      aria-busy="true"
      aria-live="polite"
      className="flex flex-col gap-2 rounded-lg border border-border p-4"
    >
      <span className="sr-only">{label}</span>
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

/** A list failed: the problem's own words and what to do, with a retry. */
export function LoadFailed({
  error,
  retry,
}: {
  error: unknown;
  retry: () => void;
}) {
  const [title, body] =
    error instanceof OrvanoApiError
      ? [error.detail, error.hint]
      : error instanceof OrvanoNetworkError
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
