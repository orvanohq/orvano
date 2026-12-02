"use client";

import { useInfiniteQuery } from "@tanstack/react-query";

import { apiFetch } from "@/lib/api/client";
import type {
  InvitationBody,
  InvitationCreatedBody,
  MemberBody,
  MemberRole,
  Page,
} from "@/lib/api/types";

export const invitationsKey = ["invitations"] as const;

/** `GET /v1/invitations`, admins only (spec 0011, AC-5). */
export function useInvitationsQuery(enabled: boolean) {
  return useInfiniteQuery({
    queryKey: invitationsKey,
    queryFn: ({ pageParam, signal }) =>
      apiFetch<Page<InvitationBody>>(
        pageParam
          ? `/invitations?cursor=${encodeURIComponent(pageParam)}`
          : "/invitations",
        { signal },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    enabled,
    retry: false,
  });
}

/** `POST /v1/invitations`: a new link for an email and role. Inviting the same email again replaces its link. */
export function invite(email: string, role: MemberRole) {
  return apiFetch<InvitationCreatedBody>("/invitations", {
    method: "POST",
    body: { email, role },
  });
}

/** `DELETE /v1/invitations/{id}`. */
export function revokeInvitation(id: string) {
  return apiFetch<void>(`/invitations/${encodeURIComponent(id)}`, {
    method: "DELETE",
  });
}

/** `PATCH /v1/members/{id}`. */
export function changeRole(memberId: string, role: MemberRole) {
  return apiFetch<MemberBody>(`/members/${encodeURIComponent(memberId)}`, {
    method: "PATCH",
    body: { role },
  });
}

/** `DELETE /v1/members/{id}`. */
export function removeMember(memberId: string) {
  return apiFetch<void>(`/members/${encodeURIComponent(memberId)}`, {
    method: "DELETE",
  });
}

/** What each role may do, in one line, for the invite dialog. */
export const roleDescriptions = {
  admin: "Everything, including members, instance settings and the audit log.",
  developer:
    "Builds and changes everything inside projects, and makes projects.",
  viewer: "Reads everything, and changes nothing.",
} as const;
