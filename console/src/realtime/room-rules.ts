"use client";

import { useInfiniteQuery } from "@tanstack/react-query";
import { z } from "zod";

import type { ProjectId, RoomRule } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of a project's room rules (spec 0044). */
export function roomRulesKey(project: string) {
  return ["room-rules", project] as const;
}

/** `GET /v1/realtime/room_rules` for one project, ordered by prefix, 50 at a time (spec 0044, AC-8). */
export function useRoomRulesQuery(project: string) {
  return useInfiniteQuery({
    queryKey: roomRulesKey(project),
    queryFn: ({ pageParam, signal }) =>
      management.roomRule.list(pageParam ? { cursor: pageParam } : {}, {
        signal,
        project: project as ProjectId,
      }),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `POST /v1/realtime/room_rules`. */
export function createRoomRule(
  project: string,
  body: { prefix: string; join: string[]; send: string[] },
) {
  return management.roomRule.create(body, { project: project as ProjectId });
}

/** `PATCH /v1/realtime/room_rules/{prefix}`: both lists; the prefix never changes. */
export function updateRoomRule(
  project: string,
  prefix: string,
  body: { join: string[]; send: string[] },
) {
  return management.roomRule.update(prefix, body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/realtime/room_rules/{prefix}`. */
export function deleteRoomRule(project: string, prefix: string) {
  return management.roomRule.delete(prefix, { project: project as ProjectId });
}

/** The room grammar of spec 0044 (AC-1): 1 to 8 segments of letters, digits, `_` and `-`, at most 128 characters. */
const roomPattern = /^[A-Za-z0-9_-]{1,64}(\.[A-Za-z0-9_-]{1,64}){0,7}$/;

/** `*`, or a room. */
export function isPrefix(text: string) {
  return text === "*" || (text.length <= 128 && roomPattern.test(text));
}

/** Principals typed as a comma separated list; blank parts are dropped, so an empty field allows nobody. */
export function principalsOf(text: string) {
  return text
    .split(",")
    .map((part) => part.trim())
    .filter((part) => part.length > 0);
}

/** A list for the table and the form: comma separated, or "Nobody" in the table. */
export function principalsText(principals: readonly string[]) {
  return principals.join(", ");
}

export const roomRuleSchema = z.object({
  prefix: z
    .string()
    .trim()
    .min(1, "Enter a prefix.")
    .refine(
      isPrefix,
      "Use * or 1 to 8 parts of letters, digits, _ and - joined by dots, such as chat or doc.team1.",
    ),
  join: z.string(),
  send: z.string(),
});

export type RoomRuleValues = z.infer<typeof roomRuleSchema>;

/** The form's values for a rule, or the defaults for a new one (signed in users for both). */
export function valuesOf(rule: RoomRule | null): RoomRuleValues {
  return rule
    ? {
        prefix: rule.prefix,
        join: principalsText(rule.join),
        send: principalsText(rule.send),
      }
    : { prefix: "", join: "users", send: "users" };
}
