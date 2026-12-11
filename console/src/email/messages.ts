"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import type { EmailSendId, ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

import { sendsKey } from "./sends";

/** The Log tab's filters, by the API's own parameter names (spec 0056, AC-14, AC-20), kept in the page address. */
export type LogFilters = {
  status: string | null;
  source: string | null;
  user_id: string | null;
  send_id: string | null;
};

export const logStatuses = ["queued", "sent", "failed", "skipped"] as const;
export const logSources = ["auth", "send"] as const;

export const logStatusLabels: Record<string, string> = {
  queued: "Queued",
  sent: "Sent",
  failed: "Failed",
  skipped: "Skipped",
};

export const logSourceLabels: Record<string, string> = {
  auth: "Auth emails",
  send: "Sends",
};

const userIdPattern = /^usr_[0-7][0-9a-hjkmnp-tv-z]{25}$/;
const sendIdPattern = /^snd_[0-7][0-9a-hjkmnp-tv-z]{25}$/;

/**
 * The filters in `params`, each kept only when the API would take it; a value it would refuse is dropped and named in
 * `dropped`, so the page can say so instead of showing an error.
 */
export function readLogFilters(params: URLSearchParams): {
  filters: LogFilters;
  dropped: string[];
} {
  const dropped: string[] = [];
  const pick = (name: keyof LogFilters, ok: (v: string) => boolean) => {
    const value = params.get(name);
    if (value === null || value === "") {
      return null;
    }
    if (!ok(value)) {
      dropped.push(name);
      return null;
    }
    return value;
  };
  return {
    filters: {
      status: pick("status", (v) =>
        (logStatuses as readonly string[]).includes(v),
      ),
      source: pick("source", (v) =>
        (logSources as readonly string[]).includes(v),
      ),
      user_id: pick("user_id", (v) => userIdPattern.test(v)),
      send_id: pick("send_id", (v) => sendIdPattern.test(v)),
    },
    dropped,
  };
}

/** The cache key of a project's log. */
export function logKey(project: string) {
  return ["email-log", project] as const;
}

/** `GET /v1/email/messages` (spec 0017, AC-15; spec 0056, AC-14): the project's emails, newest first, 25 at a time. */
export function useLogQuery(project: string, filters: LogFilters) {
  return useInfiniteQuery({
    queryKey: [...logKey(project), filters],
    queryFn: ({ pageParam, signal }) =>
      management.emailMessage.list(
        {
          limit: 25,
          ...(filters.status ? { status: filters.status } : {}),
          ...(filters.source ? { source: filters.source } : {}),
          ...(filters.user_id ? { user_id: filters.user_id } : {}),
          ...(filters.send_id ? { send_id: filters.send_id } : {}),
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/**
 * One send, for the subject the Log shows beside its emails: read once and kept, since a send's subject never
 * changes (spec 0056, AC-6).
 */
export function useSendSubjectQuery(project: string, send: EmailSendId) {
  return useQuery({
    queryKey: [...sendsKey(project), "subject", send],
    queryFn: ({ signal }) =>
      management.emailSend
        .get(send, { signal, project: project as ProjectId })
        .then((s) => s.subject),
    staleTime: Infinity,
    retry: false,
  });
}
