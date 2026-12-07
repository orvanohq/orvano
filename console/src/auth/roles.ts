"use client";

import type { Member } from "@orvano/management";

import { useSession } from "./session";

/** A member's role: `admin`, `developer` or `viewer` (spec 0011). */
export type MemberRole = Member["role"];

/** The role ladder, lowest first (spec 0011): each role may do what the ones below it may. */
const ladder: readonly MemberRole[] = ["viewer", "developer", "admin"];

/** Whether `role` is `minimum` or higher. No role (not a member yet, or no longer) is never enough. */
export function hasRole(
  role: MemberRole | null | undefined,
  minimum: MemberRole,
): boolean {
  return role ? ladder.indexOf(role) >= ladder.indexOf(minimum) : false;
}

/** The signed in account's role, from the session; `null` while it holds none. */
export function useRole(): MemberRole | null {
  return useSession()?.role ?? null;
}
