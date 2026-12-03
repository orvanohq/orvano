"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import { apiFetch } from "@/lib/api/client";
import type { Page } from "@/lib/api/types";

import type { AuditActorType } from "./filters";

/** One audit event (spec 0014, "Wire types"). Hand written until the SDK replaces it. */
export type AuditEvent = {
  id: string;
  occurred_at: string;
  actor: { type: AuditActorType; id: string | null; name: string | null };
  action: string;
  target: { type: string; id: string | null };
  organization_id: string | null;
  project_id: string | null;
  diff: {
    before: Record<string, unknown> | null;
    after: Record<string, unknown> | null;
  } | null;
  ip: string | null;
  request_id: string | null;
};

export const auditEventsKey = ["audit-events"] as const;

/** The page size of the list (spec 0014, AC-16). */
export const pageSize = 50;

/**
 * `GET /v1/audit_events`, 50 at a time, newest first. `query` is the fixed query string (a relative range already
 * resolved), so "Load more" sends the same filters and the cursor stays valid. While one page is loaded and no sheet
 * is open, coming back to the tab reloads it; otherwise rows never move under a reader (AC-19).
 */
export function useAuditEventsQuery(
  query: string,
  enabled: boolean,
  eventOpen: boolean,
) {
  return useInfiniteQuery({
    queryKey: [...auditEventsKey, query],
    queryFn: ({ pageParam, signal }) => {
      const params = new URLSearchParams(query);
      params.set("limit", String(pageSize));
      if (pageParam) {
        params.set("cursor", pageParam);
      }
      return apiFetch<Page<AuditEvent>>(`/audit_events?${params}`, {
        signal,
      });
    },
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    enabled,
    retry: false,
    refetchOnWindowFocus: (q) => q.state.data?.pages.length === 1 && !eventOpen,
  });
}

/**
 * One event for the sheet: from the loaded pages when it is there, else `GET /v1/audit_events/{id}`. `enabled`
 * is false for a value that is not a valid `aud_` ID, so it never reaches the API.
 */
export function useAuditEvent(
  id: string | null,
  loaded: AuditEvent | undefined,
  enabled: boolean,
) {
  return useQuery({
    queryKey: ["audit-event", id],
    queryFn: ({ signal }) =>
      apiFetch<AuditEvent>(`/audit_events/${encodeURIComponent(id ?? "")}`, {
        signal,
      }),
    enabled: enabled && id !== null && loaded === undefined,
    retry: false,
    refetchOnWindowFocus: false,
  });
}

const timeFormat = new Intl.DateTimeFormat("en-US", {
  year: "numeric",
  month: "short",
  day: "numeric",
  hour: "numeric",
  minute: "2-digit",
  second: "2-digit",
});

/** A time in the browser's zone to the second: "Dec 2, 2026, 9:41:07 AM". */
export function formatTime(iso: string): string {
  return timeFormat.format(new Date(iso));
}

/**
 * The same time as two parts, the date and the clock ("Dec 2, 2026," and "9:41:07 AM"), so a narrow cell breaks only
 * between them.
 */
export function formatTimeParts(iso: string): [string, string] {
  const parts = timeFormat.formatToParts(new Date(iso));
  const hour = parts.findIndex((part) => part.type === "hour");
  const join = (list: Intl.DateTimeFormatPart[]) =>
    list.map((part) => part.value).join("");
  return [join(parts.slice(0, hour)).trim(), join(parts.slice(hour)).trim()];
}

/** The same time in UTC, for titles: "2026-12-02 08:41:07 UTC". */
export function formatUtc(iso: string): string {
  return `${new Date(iso).toISOString().slice(0, 19).replace("T", " ")} UTC`;
}

/** A long ID shortened in the middle: "key_01jf8…k2m4q0". */
export function shortId(id: string): string {
  return id.length > 18 ? `${id.slice(0, 9)}…${id.slice(-6)}` : id;
}
