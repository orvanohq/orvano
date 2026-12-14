import { useInfiniteQuery } from "@tanstack/react-query";

import type { MemberRole } from "@/auth/roles";
import { management } from "@/lib/api/transport";

export const membersKey = ["members"] as const;

/** `GET /v1/members`, a page at a time, oldest first (spec 0011, AC-8). */
export function useMembersQuery() {
  return useInfiniteQuery({
    queryKey: membersKey,
    queryFn: ({ pageParam, signal }) =>
      management.member.list(pageParam ? { cursor: pageParam } : {}, {
        signal,
      }),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** The role in words, for badges and the picker. */
export const roleLabels: Record<MemberRole, string> = {
  admin: "Admin",
  developer: "Developer",
  viewer: "Viewer",
};
