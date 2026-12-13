"use client";

import { useInfiniteQuery } from "@tanstack/react-query";

import type { ApiKey, ApiKeyId, ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

/**
 * The eighteen scopes (spec 0013, "The scope list", spec 0026's `auth.forward_client_ip` and spec 0067's `logs.read`), in list order. A mirror of `ApiScopes` on the server; a
 * Playwright test checks it against the `scopes` enum in `contract/openapi.json`.
 */
export const apiScopes = [
  "auth.read",
  "auth.write",
  "auth.forward_client_ip",
  "database.read",
  "database.write",
  "email.read",
  "email.write",
  "functions.read",
  "functions.write",
  "logs.read",
  "realtime.read",
  "realtime.write",
  "sites.read",
  "sites.write",
  "storage.read",
  "storage.write",
  "webhooks.read",
  "webhooks.write",
] as const;

export type ApiScope = (typeof apiScopes)[number];

/**
 * The scope a server rendered app's forwarding key holds (spec 0026, AC-15): it names each end user's address and
 * calls nothing, so a key with it holds no other scope.
 */
export const forwardScope = "auth.forward_client_ip" satisfies ApiScope;

/** Every scope a working key may hold: all but `forwardScope`. */
export const workScopes = apiScopes.filter((s) => s !== forwardScope);

/** The services, each with its read and write scope (Logs has no write), for the create dialog. */
export const scopeGroups: {
  service: string;
  read: ApiScope;
  write?: ApiScope;
}[] = [
  { service: "Auth", read: "auth.read", write: "auth.write" },
  { service: "Database", read: "database.read", write: "database.write" },
  { service: "Email", read: "email.read", write: "email.write" },
  { service: "Functions", read: "functions.read", write: "functions.write" },
  { service: "Logs", read: "logs.read" },
  { service: "Realtime", read: "realtime.read", write: "realtime.write" },
  { service: "Sites", read: "sites.read", write: "sites.write" },
  { service: "Storage", read: "storage.read", write: "storage.write" },
  { service: "Webhooks", read: "webhooks.read", write: "webhooks.write" },
];

/** `live` (the default) or `all`, which also holds revoked and expired keys. */
export type KeyFilter = "live" | "all";

/** The cache key of a project's keys; every change invalidates `["api-keys", project]`. */
export function apiKeysKey(project: string, status?: KeyFilter) {
  return status
    ? (["api-keys", project, status] as const)
    : (["api-keys", project] as const);
}

/** `GET /v1/api_keys` for one project, newest first, 50 at a time (spec 0013, AC-4). */
export function useApiKeysQuery(project: string, status: KeyFilter) {
  return useInfiniteQuery({
    queryKey: apiKeysKey(project, status),
    queryFn: ({ pageParam, signal }) =>
      management.apiKey.list(
        {
          ...(status === "all" ? { status: "all" } : {}),
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `POST /v1/api_keys`. The answer holds the secret, shown this once. */
export function createApiKey(
  project: string,
  body: { name: string; scopes: ApiScope[]; expires_at: string | null },
) {
  return management.apiKey.create(body, { project: project as ProjectId });
}

/** `PATCH /v1/api_keys/{id}`: the name is all that can change. */
export function renameApiKey(project: string, id: ApiKeyId, name: string) {
  return management.apiKey.update(
    id,
    { name },
    { project: project as ProjectId },
  );
}

/** `DELETE /v1/api_keys/{id}`: the key stops working at once. */
export function revokeApiKey(project: string, id: ApiKeyId) {
  return management.apiKey.revoke(id, { project: project as ProjectId });
}

/** `POST /v1/api_keys/{id}/roll`. The answer holds the new secret, shown this once. */
export function rollApiKey(
  project: string,
  id: ApiKeyId,
  gracePeriodSeconds: number,
) {
  return management.apiKey.roll(
    id,
    { grace_period_seconds: gracePeriodSeconds },
    { project: project as ProjectId },
  );
}

/** The expiry choices of the create dialog; 90 days comes first. */
export type ExpiryChoice = "30" | "90" | "365" | "custom" | "never";

export const expiryChoices: { value: ExpiryChoice; label: string }[] = [
  { value: "30", label: "30 days" },
  { value: "90", label: "90 days" },
  { value: "365", label: "1 year" },
  { value: "custom", label: "A custom date" },
  { value: "never", label: "No expiry" },
];

/**
 * The `expires_at` a choice sends, worked out from the browser's clock when the form submits: now plus the days,
 * the end of the chosen local day (23:59:59.999) as UTC, or `null` for no expiry.
 */
export function expiresAtOf(
  choice: ExpiryChoice,
  customDate: string,
  now: Date = new Date(),
): string | null {
  switch (choice) {
    case "never":
      return null;
    case "custom": {
      const [year, month, day] = customDate.split("-").map(Number);
      return new Date(year!, month! - 1, day!, 23, 59, 59, 999).toISOString();
    }
    default:
      return new Date(
        now.getTime() + Number(choice) * 24 * 60 * 60 * 1000,
      ).toISOString();
  }
}

/** The grace period choices of a roll, in seconds; 24 hours comes first. */
export const graceChoices: { seconds: number; label: string }[] = [
  { seconds: 0, label: "Now" },
  { seconds: 3600, label: "1 hour" },
  { seconds: 86400, label: "24 hours" },
  { seconds: 604800, label: "7 days" },
];

/** How a key's secret shows in the table: `ork_…` and its last four characters. */
export function maskedSecret(key: ApiKey): string {
  return `ork_…${key.secret_hint}`;
}
