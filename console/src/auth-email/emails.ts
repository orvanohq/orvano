"use client";

import { useInfiniteQuery } from "@tanstack/react-query";

import type { ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of a project's email records. */
export function emailMessagesKey(project: string) {
  return ["email-messages", project] as const;
}

/** `GET /v1/email/messages` (spec 0017, AC-15): the project's auth emails (`source=auth`, spec 0054), newest first, 25 at a time. */
export function useEmailMessagesQuery(project: string) {
  return useInfiniteQuery({
    queryKey: emailMessagesKey(project),
    queryFn: ({ pageParam, signal }) =>
      management.emailMessage.list(
        {
          limit: 25,
          source: "auth",
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

const timeFormat = new Intl.DateTimeFormat("en-US", {
  month: "short",
  day: "numeric",
  hour: "numeric",
  minute: "2-digit",
});

/** A time in the browser's zone to the minute: "Dec 6, 9:41 AM". */
export function formatSentTime(iso: string): string {
  return timeFormat.format(new Date(iso));
}
