"use client";

import { useQueryClient } from "@tanstack/react-query";
import {
  CircleAlert,
  CircleCheck,
  CircleMinus,
  Clock,
  MailPlus,
  type LucideIcon,
} from "lucide-react";
import { useState } from "react";
import type { Invitation, InvitationCreated } from "@orvano/management";

import { EmptyState } from "@/components/empty-state";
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

import { problemOf, type ActionProblem } from "./action-alert";
import { ConfirmDialog } from "./confirm-dialog";
import { EmailLinkCheckbox, useCanEmail } from "./email-link-checkbox";
import { InviteDialog } from "./invite-dialog";
import {
  emailStateLabels,
  emailStateOf,
  invitationsKey,
  invite,
  type EmailState,
  revokeInvitation,
  useInvitationsQuery,
} from "./invitations";
import { formatDate, roleLabels } from "./members";
import { LoadFailed, MembersLoading } from "./members-table";

const emailIcons: Record<EmailState, LucideIcon> = {
  sent: CircleCheck,
  sending: Clock,
  failed: CircleAlert,
  none: CircleMinus,
};

/** An invitation's email as a word with an icon, and a failed one's error under it (spec 0024, AC-17). */
function EmailStatus({ invitation }: { invitation: Invitation }) {
  const state = emailStateOf(invitation);
  const Icon = emailIcons[state];
  return (
    <div className="flex flex-col gap-1">
      <span
        className={
          state === "failed"
            ? "inline-flex items-center gap-1.5 text-destructive"
            : "inline-flex items-center gap-1.5 text-ink-muted"
        }
      >
        <Icon aria-hidden="true" className="size-4 shrink-0" />
        {emailStateLabels[state]}
      </span>
      {state === "failed" && invitation.email_delivery?.error && (
        <span className="font-mono text-mono-small break-words text-destructive">
          {invitation.email_delivery.error}
        </span>
      )}
    </div>
  );
}

/**
 * Pending invitations, admins only (spec 0011, "Members page"): who was invited, with which role, by whom, until
 * when and whether the link was emailed (spec 0024), with "Copy new link" (the same email and role again after a
 * confirm, so the old link stops working) and "Revoke".
 */
export function PendingInvitations({
  onProblem,
}: {
  onProblem: (problem: ActionProblem | null) => void;
}) {
  const client = useQueryClient();
  const invitations = useInvitationsQuery(true);
  const [shown, setShown] = useState<InvitationCreated | null>(null);
  const [renewing, setRenewing] = useState<Invitation | null>(null);
  const [renewEmail, setRenewEmail] = useState(true);
  const canEmail = useCanEmail();
  const [revoking, setRevoking] = useState<Invitation | null>(null);
  const [busy, setBusy] = useState<string | null>(null);

  const renew = async (invitation: Invitation, sendEmail: boolean) => {
    onProblem(null);
    setBusy(invitation.id);
    try {
      setShown(await invite(invitation.email, invitation.role, sendEmail));
      await client.invalidateQueries({ queryKey: invitationsKey });
    } catch (error) {
      onProblem(problemOf(error));
    } finally {
      setBusy(null);
    }
  };

  return (
    <section
      aria-labelledby="pending-invitations"
      className="flex flex-col gap-3"
    >
      <h2 id="pending-invitations" className="text-h2 text-ink">
        Pending invitations
      </h2>
      {invitations.isPending ? (
        <MembersLoading label="Loading invitations" />
      ) : invitations.isError ? (
        <LoadFailed
          error={invitations.error}
          retry={() => void invitations.refetch()}
        />
      ) : invitations.data.pages[0].data.length === 0 ? (
        <EmptyState icon={MailPlus} title="No pending invitations">
          People you invite show here until they join.
        </EmptyState>
      ) : (
        <TableScroll label="Invitations waiting to be used">
          <Table>
            <caption className="sr-only">Pending invitations</caption>
            <TableHeader>
              <TableRow className="hover:bg-transparent">
                <TableHead scope="col">Email</TableHead>
                <TableHead scope="col">Role</TableHead>
                <TableHead scope="col">Invited by</TableHead>
                <TableHead scope="col">Expires</TableHead>
                <TableHead scope="col">Email</TableHead>
                <TableHead scope="col">
                  <span className="sr-only">Actions</span>
                </TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {invitations.data.pages
                .flatMap((page) => page.data)
                .map((invitation) => (
                  <TableRow key={invitation.id}>
                    <TableCell className="font-medium text-ink">
                      {invitation.email}
                    </TableCell>
                    <TableCell>
                      <Badge
                        variant={
                          invitation.role === "admin" ? "brand" : "neutral"
                        }
                      >
                        {roleLabels[invitation.role]}
                      </Badge>
                    </TableCell>
                    <TableCell className="text-ink-muted">
                      {invitation.invited_by?.name ?? "A removed member"}
                    </TableCell>
                    <TableCell className="text-ink-muted">
                      {invitation.expired ? (
                        <Badge variant="warning" dot>
                          Expired
                        </Badge>
                      ) : (
                        <time dateTime={invitation.expires_at}>
                          {formatDate(invitation.expires_at)}
                        </time>
                      )}
                    </TableCell>
                    <TableCell>
                      <EmailStatus invitation={invitation} />
                    </TableCell>
                    <TableCell className="text-right">
                      <span className="inline-flex gap-1">
                        <Button
                          variant="ghost"
                          size="sm"
                          disabled={busy === invitation.id}
                          aria-label={`Copy new link for ${invitation.email}`}
                          onClick={() => {
                            setRenewEmail(true);
                            setRenewing(invitation);
                          }}
                        >
                          Copy new link
                        </Button>
                        <Button
                          variant="ghost"
                          size="sm"
                          aria-label={`Revoke the invitation for ${invitation.email}`}
                          onClick={() => setRevoking(invitation)}
                        >
                          Revoke
                        </Button>
                      </span>
                    </TableCell>
                  </TableRow>
                ))}
            </TableBody>
          </Table>
        </TableScroll>
      )}
      {invitations.hasNextPage && (
        <div>
          <Button
            variant="secondary"
            onClick={() => void invitations.fetchNextPage()}
            disabled={invitations.isFetchingNextPage}
          >
            {invitations.isFetchingNextPage ? "Loading…" : "Load more"}
          </Button>
        </div>
      )}
      <InviteDialog
        open={shown !== null}
        onOpenChange={(open) => !open && setShown(null)}
        shown={shown}
      />
      <ConfirmDialog
        open={renewing !== null}
        onOpenChange={(open) => !open && setRenewing(null)}
        title={`Make a new link for ${renewing?.email ?? ""}?`}
        description="The current link stops working."
        action="Make new link"
        onConfirm={async () => {
          if (renewing) {
            await renew(renewing, canEmail && renewEmail);
          }
        }}
      >
        <EmailLinkCheckbox
          checked={renewEmail}
          onCheckedChange={setRenewEmail}
          canEmail={canEmail}
        />
      </ConfirmDialog>
      <ConfirmDialog
        open={revoking !== null}
        onOpenChange={(open) => !open && setRevoking(null)}
        title={`Revoke the invitation for ${revoking?.email ?? ""}?`}
        description="Its link stops working at once. You can invite them again later."
        action="Revoke"
        destructive
        onConfirm={async () => {
          if (!revoking) {
            return;
          }
          onProblem(null);
          try {
            await revokeInvitation(revoking.id);
          } catch (error) {
            onProblem(problemOf(error));
          }
          await client.invalidateQueries({ queryKey: invitationsKey });
        }}
      />
    </section>
  );
}
