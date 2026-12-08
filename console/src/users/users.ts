"use client";

import {
  useInfiniteQuery,
  useQuery,
  useQueryClient,
} from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";

import type {
  AuthUserListParams,
  ProjectId,
  UpdateUserRequest,
  User,
  UserId,
  UserIdentityId,
  UserSessionId,
} from "@orvano/management";

import { baseField } from "@/auth/form-problems";
import { management } from "@/lib/api/transport";

/** Every cached read of a project's users starts with this key, so one change can refresh them all. */
export function usersKey(project: string) {
  return ["auth-users", project] as const;
}

/** The cache key of one user. */
export function userKey(project: string, user: string) {
  return [...usersKey(project), "user", user] as const;
}

/** The cache key of one user's sessions. */
export function userSessionsKey(project: string, user: string) {
  return [...userKey(project, user), "sessions"] as const;
}

/** The real `UserId` text (spec 0005): `usr_`, then 26 lowercase Crockford base32 characters, the first 0 to 7. */
export const userIdPattern = /^usr_[0-7][0-9a-hjkmnp-tv-z]{25}$/;

/** A label (spec 0027, AC-4): 1 to 36 characters, lowercase letters, digits, `_` and `-`, not starting with `_` or `-`. */
export const labelPattern = /^[a-z0-9][a-z0-9_-]{0,35}$/;

/** At most this many labels per user (AC-4). */
export const maxLabels = 20;

/** The words shown for a label that breaks the format. */
export const labelRule =
  "Use 1 to 36 lowercase letters, digits, _ or -, starting with a letter or digit.";

/** The status filter's values (AC-17): `all` sends no `blocked`. */
export const statusValues = ["all", "active", "blocked"] as const;
export type UserStatus = (typeof statusValues)[number];

/** The Users page filters as they sit in the page address (AC-17): `q`, `label` and `status`. */
export type UserFilters = {
  q?: string;
  label?: string;
  status?: Exclude<UserStatus, "all">;
};

/** The filters of an address, and a message for each bad one, which then sends no call. */
export type ParsedUserFilters = {
  filters: UserFilters;
  errors: { q?: string; label?: string };
};

/** Reads the filters from the page address. An unknown `status` reads as all users. */
export function parseUserFilters(params: URLSearchParams): ParsedUserFilters {
  const filters: UserFilters = {};
  const errors: ParsedUserFilters["errors"] = {};
  const q = params.get("q")?.trim();
  if (q) {
    filters.q = q;
    if (q.length > 254) {
      errors.q = "Use at most 254 characters.";
    }
  }
  const label = params.get("label")?.trim();
  if (label) {
    filters.label = label;
    if (!labelPattern.test(label)) {
      errors.label = labelRule;
    }
  }
  const status = params.get("status");
  if (status === "active" || status === "blocked") {
    filters.status = status;
  }
  return { filters, errors };
}

/** Whether any filter is set. */
export function hasUserFilters(filters: UserFilters): boolean {
  return (
    filters.q !== undefined ||
    filters.label !== undefined ||
    filters.status !== undefined
  );
}

/** The Users page address for a project and filters, the project first. */
export function usersAddress(
  route: string,
  project: string,
  filters: UserFilters,
): string {
  const params = new URLSearchParams({ project });
  if (filters.q) {
    params.set("q", filters.q);
  }
  if (filters.label) {
    params.set("label", filters.label);
  }
  if (filters.status) {
    params.set("status", filters.status);
  }
  return `${route}?${params.toString()}`;
}

/** The list call's parameters (AC-1): `status` becomes `blocked=false` or `blocked=true`, all sends none. */
export function listParamsOf(filters: UserFilters): AuthUserListParams {
  const params: AuthUserListParams = {};
  if (filters.q) {
    params.search = filters.q;
  }
  if (filters.label) {
    params.label = filters.label;
  }
  if (filters.status) {
    params.blocked = filters.status === "blocked" ? "true" : "false";
  }
  return params;
}

/** `GET /v1/auth/users` (spec 0027, AC-1): the project's users, newest first, 25 at a time. */
export function useUsersQuery(
  project: string,
  filters: UserFilters,
  enabled: boolean,
) {
  const params = listParamsOf(filters);
  return useInfiniteQuery({
    queryKey: [...usersKey(project), "list", params],
    queryFn: ({ pageParam, signal }) =>
      management.authUser.list(
        { ...params, limit: 25, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    enabled,
    retry: false,
  });
}

/** `GET /v1/auth/users/{user_id}` (AC-2). */
export function useUserQuery(project: string, user: string) {
  return useQuery({
    queryKey: userKey(project, user),
    queryFn: ({ signal }) =>
      management.authUser.get(user as UserId, {
        signal,
        project: project as ProjectId,
      }),
    retry: false,
  });
}

/** `GET /v1/auth/users/{user_id}/sessions` (AC-9): the user's live sessions, newest first, 25 at a time. */
export function useUserSessionsQuery(project: string, user: string) {
  return useInfiniteQuery({
    queryKey: userSessionsKey(project, user),
    queryFn: ({ pageParam, signal }) =>
      management.authUser.listSessions(
        user as UserId,
        { limit: 25, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `PATCH /v1/auth/users/{user_id}` (AC-3): only the fields sent change. */
export function updateUser(
  project: string,
  user: string,
  body: UpdateUserRequest,
): Promise<User> {
  return management.authUser.update(user as UserId, body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/auth/users/{user_id}` (AC-8). */
export function deleteUser(project: string, user: string): Promise<void> {
  return management.authUser.delete(user as UserId, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/auth/users/{user_id}/sessions` (AC-9): ends every session of the user. */
export function endUserSessions(project: string, user: string): Promise<void> {
  return management.authUser.endSessions(user as UserId, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/auth/users/{user_id}/sessions/{session_id}` (AC-9). */
export function endUserSession(
  project: string,
  user: string,
  session: string,
): Promise<void> {
  return management.authUser.endSession(
    user as UserId,
    session as UserSessionId,
    { project: project as ProjectId },
  );
}

/** `DELETE /v1/auth/users/{user_id}/identities/{identity_id}` (AC-10). */
export function deleteUserIdentity(
  project: string,
  user: string,
  identity: string,
): Promise<void> {
  return management.authUser.deleteIdentity(
    user as UserId,
    identity as UserIdentityId,
    { project: project as ProjectId },
  );
}

/** A sign in method a user can use, as the console names it. */
export type UserMethod = "password" | "email" | "google" | "apple" | "other";

/**
 * The ways a user can sign in ("Value sourcing", console user page): a password when `has_password`, magic link and
 * passcode when there is an email, and each Google or Apple account.
 */
export function methodsOf(user: User): UserMethod[] {
  const methods: UserMethod[] = [];
  if (user.has_password) {
    methods.push("password");
  }
  if (user.email) {
    methods.push("email");
  }
  for (const provider of ["google", "apple"] as const) {
    if (user.identities.some((identity) => identity.provider === provider)) {
      methods.push(provider);
    }
  }
  if (
    user.identities.some(
      (identity) =>
        identity.provider !== "google" && identity.provider !== "apple",
    )
  ) {
    methods.push("other");
  }
  return methods;
}

/** A provider's name in words. */
export function providerName(provider: string): string {
  return provider === "google"
    ? "Google"
    : provider === "apple"
      ? "Apple"
      : provider;
}

/** How a session started, in words (spec 0016's `sign_in_method` values). */
export function sessionMethodName(method: string): string {
  const names: Record<string, string> = {
    password: "Password",
    magic_link: "Magic link",
    passcode: "Passcode",
    google: "Google",
    apple: "Apple",
    server: "Server key",
  };
  return names[method] ?? method;
}

/**
 * Whether the password note shows (spec 0027, "Unproven password note from data"): a password set before the email
 * was verified, or a password with an unverified email.
 */
export function passwordUnproven(user: User): boolean {
  if (!user.has_password) {
    return false;
  }
  if (user.email_verified_at === null) {
    return true;
  }
  return (
    user.password_changed_at !== null &&
    Date.parse(user.password_changed_at) < Date.parse(user.email_verified_at)
  );
}

const timeFormat = new Intl.DateTimeFormat("en-US", {
  year: "numeric",
  month: "short",
  day: "numeric",
  hour: "numeric",
  minute: "2-digit",
});

/** A time to the minute in the browser's zone: "Dec 6, 2026, 9:41 AM". */
export function formatTime(iso: string): string {
  return timeFormat.format(new Date(iso));
}

/**
 * Saves a change to one user and puts the answer in the cache; the lists refresh, and so do the sessions when the
 * change ends them (a password set or cleared, a block).
 */
export function useSaveUser(project: string, user: string) {
  const client = useQueryClient();
  return async (body: UpdateUserRequest): Promise<User> => {
    const next = await updateUser(project, user, body);
    client.setQueryData(userKey(project, user), next);
    void client.invalidateQueries({ queryKey: [...usersKey(project), "list"] });
    if (body.password !== undefined || body.blocked === true) {
      void client.invalidateQueries({
        queryKey: userSessionsKey(project, user),
      });
    }
    return next;
  };
}

/** The messages a validation problem gives for one field (items of a list count for the list), joined. */
export function fieldProblem(
  error: unknown,
  field: string,
): string | undefined {
  if (
    !(error instanceof OrvanoApiError) ||
    error.code !== "request.validation_failed"
  ) {
    return undefined;
  }
  const details = error.errors
    .filter((e) => baseField(e.field) === field)
    .map((e) => e.detail);
  return details.length > 0 ? details.join(" ") : undefined;
}
