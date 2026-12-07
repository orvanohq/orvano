"use client";

import { useInfiniteQuery } from "@tanstack/react-query";

import type { Invitation, InvitationId, MemberId } from "@orvano/management";

import type { MemberRole } from "@/auth/roles";
import { management } from "@/lib/api/transport";

export const invitationsKey = ["invitations"] as const;

/** `GET /v1/invitations`, admins only (spec 0011, AC-5). */
export function useInvitationsQuery(enabled: boolean) {
  return useInfiniteQuery({
    queryKey: invitationsKey,
    queryFn: ({ pageParam, signal }) =>
      management.invitation.list(pageParam ? { cursor: pageParam } : {}, {
        signal,
      }),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    enabled,
    retry: false,
  });
}

/**
 * `POST /v1/invitations`: a new link for an email and role, emailed to them unless `sendEmail` is false or SMTP is
 * not set up (spec 0024, AC-3). Inviting the same email again replaces its link.
 */
export function invite(email: string, role: MemberRole, sendEmail: boolean) {
  return management.invitation.create({ email, role, send_email: sendEmail });
}

/** The words and icon state of an invitation's email (spec 0024, AC-17). */
export type EmailState = "sent" | "sending" | "failed" | "none";

/** Where an invitation's email stands: `queued` reads "Sending", no email "Not emailed". */
export function emailStateOf(invitation: Invitation): EmailState {
  switch (invitation.email_delivery?.status) {
    case "sent":
      return "sent";
    case "failed":
      return "failed";
    case "queued":
      return "sending";
    default:
      return "none";
  }
}

export const emailStateLabels: Record<EmailState, string> = {
  sent: "Sent",
  sending: "Sending",
  failed: "Failed",
  none: "Not emailed",
};

/** `DELETE /v1/invitations/{id}`. */
export function revokeInvitation(id: InvitationId) {
  return management.invitation.revoke(id);
}

/** `PATCH /v1/members/{id}`. */
export function changeRole(memberId: MemberId, role: MemberRole) {
  return management.member.update(memberId, { role });
}

/** `DELETE /v1/members/{id}`. */
export function removeMember(memberId: MemberId) {
  return management.member.remove(memberId);
}

/** What each role may do, in one line, for the invite dialog. */
export const roleDescriptions = {
  admin: "Everything, including members, instance settings and the audit log.",
  developer:
    "Builds and changes everything inside projects, and makes projects.",
  viewer: "Reads everything, and changes nothing.",
} as const;
