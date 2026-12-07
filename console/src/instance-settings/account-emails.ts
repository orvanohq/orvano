"use client";

import { useInfiniteQuery } from "@tanstack/react-query";

import { management } from "@/lib/api/transport";

/** The cache key of the instance's account email records. */
export const accountEmailsKey = ["account-emails"] as const;

/**
 * `GET /v1/email/account_messages` (spec 0024, AC-8): invite links and console password resets, newest first, 25 at
 * a time. Admins only.
 */
export function useAccountEmailsQuery() {
  return useInfiniteQuery({
    queryKey: accountEmailsKey,
    queryFn: ({ pageParam, signal }) =>
      management.accountEmail.list(
        { limit: 25, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** The words for each account email kind. */
export const accountKindLabels: Record<string, string> = {
  invitation: "Invitation",
  password_reset: "Password reset",
};
