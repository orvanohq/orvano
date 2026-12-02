"use client";

import { useInfiniteQuery } from "@tanstack/react-query";

import { apiFetch } from "@/lib/api/client";
import type { MemberBody, Page } from "@/lib/api/types";

export const membersKey = ["members"] as const;

/** `GET /v1/members`, a page at a time, oldest first (spec 0011, AC-8). */
export function useMembersQuery() {
  return useInfiniteQuery({
    queryKey: membersKey,
    queryFn: ({ pageParam, signal }) =>
      apiFetch<Page<MemberBody>>(
        pageParam
          ? `/members?cursor=${encodeURIComponent(pageParam)}`
          : "/members",
        { signal },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

const dateFormat = new Intl.DateTimeFormat("en-US", {
  year: "numeric",
  month: "short",
  day: "numeric",
});

/** A date in words: "Dec 1, 2026". */
export function formatDate(iso: string): string {
  return dateFormat.format(new Date(iso));
}

const relative = new Intl.RelativeTimeFormat("en-US", { numeric: "auto" });

/** How long ago, in words: "5 minutes ago", "yesterday". `null` reads "Never". */
export function formatAgo(
  iso: string | null,
  now: number = Date.now(),
): string {
  if (!iso) {
    return "Never";
  }
  const seconds = Math.round((new Date(iso).getTime() - now) / 1000);
  const steps: [Intl.RelativeTimeFormatUnit, number][] = [
    ["year", 31_536_000],
    ["month", 2_592_000],
    ["week", 604_800],
    ["day", 86_400],
    ["hour", 3_600],
    ["minute", 60],
  ];
  for (const [unit, size] of steps) {
    if (Math.abs(seconds) >= size) {
      return relative.format(Math.round(seconds / size), unit);
    }
  }
  return "Just now";
}

/** The role in words, for badges and the picker. */
export const roleLabels = {
  admin: "Admin",
  developer: "Developer",
  viewer: "Viewer",
} as const;
