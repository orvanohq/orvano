"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type { Approval, ApprovalId, ProjectId } from "@orvano/management";

import type { Status } from "@/components/status-dot";
import { management } from "@/lib/api/transport";

/** Every cached approval list of a project starts with this key, so one decision refreshes them all (spec 0061). */
export function approvalsKey(project: string) {
  return ["approvals", project] as const;
}

/** The cache key of the top bar's pending count (AC-19). */
export function approvalsCountKey(project: string) {
  return ["approvals-count", project] as const;
}

/** `GET /v1/approvals?status=pending|decided` (AC-4): newest first, a page at a time. */
export function useApprovalsQuery(
  project: string,
  status: "pending" | "decided",
) {
  return useInfiniteQuery({
    queryKey: [...approvalsKey(project), status],
    queryFn: ({ pageParam, signal }) =>
      management.approval.list(
        {
          status,
          limit: status === "pending" ? 50 : 20,
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `GET /v1/approvals/count` (AC-5, AC-19): read again every 30 seconds and on window focus. */
export function useApprovalsCountQuery(project: string) {
  return useQuery({
    queryKey: approvalsCountKey(project),
    queryFn: ({ signal }) =>
      management.approval.countPending({
        signal,
        project: project as ProjectId,
      }),
    refetchInterval: 30_000,
    refetchOnWindowFocus: true,
    retry: false,
  });
}

/** `POST /v1/approvals/{approval_id}/approve` (AC-7): the change runs as the person approving it. */
export function approveApproval(project: string, id: string) {
  return management.approval.approve(
    id as ApprovalId,
    {},
    { project: project as ProjectId },
  );
}

/** `POST /v1/approvals/{approval_id}/reject` (AC-12), with an optional note the agent reads. */
export function rejectApproval(project: string, id: string, note: string) {
  return management.approval.reject(id as ApprovalId, note ? { note } : {}, {
    project: project as ProjectId,
  });
}

/** At most 500 characters after trimming, and no control character but a line feed: the server's `note` rule. */
export const noteSchema = z
  .string()
  .transform((value) => value.trim())
  .pipe(
    z
      .string()
      .max(500, "Keep the note to 500 characters or fewer.")
      .refine((value) => !/[\u0000-\u0009\u000b-\u001f\u007f]/.test(value), {
        message:
          "Use plain text: the note may hold line breaks, not tabs or other control characters.",
      }),
  );

/** Whether the agent that asked can still run the change (AC-18): only a live token can. */
export function agentCanRun(approval: Pick<Approval, "agent">): boolean {
  return approval.agent.status === "live";
}

/** How the agent asked, as the card's badge says it. */
export function viaText(via: string): string {
  return via === "mcp" ? "via MCP" : "via API";
}

/** Who issued the agent's token, as the card's header names them. */
export function issuerText(approval: Pick<Approval, "issued_by">): string {
  return (
    approval.issued_by.email ??
    approval.issued_by.name ??
    "a member who has left"
  );
}

/** The badge and the consequence line under the preview (AC-18). */
export function consequence(approval: Pick<Approval, "preview">): {
  badge: string;
  line: string;
} {
  const affects = approval.preview.affects.join(", ");
  if (approval.preview.destructive) {
    return {
      badge: "Destructive",
      line: affects
        ? `Data in ${affects} cannot be recovered except from a backup.`
        : "Data it drops cannot be recovered except from a backup.",
    };
  }
  return {
    badge: "Changes rules",
    line: affects
      ? `It changes who may read or write rows in ${affects}.`
      : "It changes who may read or write rows.",
  };
}

/** The approve dialog's description: what runs, as the server built it, never the agent's own words (AC-18). */
export function approveQuestion(approval: Pick<Approval, "preview">): string {
  const affects = approval.preview.affects.join(", ");
  if (approval.preview.destructive) {
    return `It runs as you and cannot be undone. It drops: ${affects || "the data the plan names"}.`;
  }
  return `It runs as you and cannot be undone. It changes who may read or write rows in: ${affects || "the tables the plan names"}.`;
}

/** Each decision in words, with its dot colour, so it never rests on colour alone. */
export const decisionLabels: Record<string, { word: string; status: Status }> =
  {
    approved: { word: "Approved", status: "success" },
    rejected: { word: "Rejected", status: "danger" },
    voided: { word: "Voided", status: "warning" },
    expired: { word: "Expired", status: "warning" },
  };

const units: [Intl.RelativeTimeFormatUnit, number][] = [
  ["year", 365 * 24 * 3600],
  ["month", 30 * 24 * 3600],
  ["week", 7 * 24 * 3600],
  ["day", 24 * 3600],
  ["hour", 3600],
  ["minute", 60],
];

/** A time relative to now in words ("3 minutes ago", "in 23 hours"), by `Intl.RelativeTimeFormat`. */
export function relativeTime(iso: string, now: number = Date.now()): string {
  const seconds = Math.round((new Date(iso).getTime() - now) / 1000);
  const format = new Intl.RelativeTimeFormat(undefined, { numeric: "auto" });
  for (const [unit, size] of units) {
    if (Math.abs(seconds) >= size) {
      return format.format(Math.round(seconds / size), unit);
    }
  }
  return format.format(0, "minute");
}

/** The exact time, for a `<time>` element's title. */
export function exactTime(iso: string): string {
  return new Date(iso).toLocaleString(undefined, {
    dateStyle: "medium",
    timeStyle: "short",
  });
}
