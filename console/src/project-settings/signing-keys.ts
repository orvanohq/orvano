"use client";

import { useQuery } from "@tanstack/react-query";

import type { ProjectId, SigningKey, SigningKeyId } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of a project's signing keys; every change invalidates it. */
export function signingKeysKey(project: string) {
  return ["signing-keys", project] as const;
}

/**
 * `GET /v1/signing_keys` (spec 0016, AC-16): the project's current and retiring keys, newest first. A project holds
 * at most five, so every page is read.
 */
export function useSigningKeysQuery(project: string) {
  return useQuery({
    queryKey: signingKeysKey(project),
    queryFn: async ({ signal }) => {
      const keys: SigningKey[] = [];
      for await (const key of management.signingKey.listAll(
        {},
        { signal, project: project as ProjectId },
      )) {
        keys.push(key);
      }
      return keys;
    },
    retry: false,
  });
}

/** `POST /v1/signing_keys`: a new current key; with `revokePrevious` every other key is deleted at once. */
export function rotateSigningKey(project: string, revokePrevious: boolean) {
  return management.signingKey.rotate(
    { revoke_previous: revokePrevious },
    { project: project as ProjectId },
  );
}

/** `DELETE /v1/signing_keys/{id}`: a retiring key stops verifying tokens at once. */
export function revokeSigningKey(project: string, id: SigningKeyId) {
  return management.signingKey.revoke(id, { project: project as ProjectId });
}

const timeFormat = new Intl.DateTimeFormat("en-US", {
  dateStyle: "medium",
  timeStyle: "short",
});

/** A date with its time, for "Retiring until": a key retires about 20 minutes after a rotation. */
export function formatDateTime(iso: string): string {
  return timeFormat.format(new Date(iso));
}
