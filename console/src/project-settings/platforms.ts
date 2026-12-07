"use client";

import { useInfiniteQuery } from "@tanstack/react-query";

import type { Platform, PlatformId, ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** A platform's type: `web`, `ios` or `android` (spec 0012). */
export type PlatformType = Platform["type"];

/** The cache key of a project's platforms. */
export function platformsKey(project: string) {
  return ["platforms", project] as const;
}

/** `GET /v1/platforms` for one project, oldest first, 50 at a time (spec 0012, AC-9). */
export function usePlatformsQuery(project: string) {
  return useInfiniteQuery({
    queryKey: platformsKey(project),
    queryFn: ({ pageParam, signal }) =>
      management.platform.list(pageParam ? { cursor: pageParam } : {}, {
        signal,
        project: project as ProjectId,
      }),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `POST /v1/platforms`. */
export function createPlatform(
  project: string,
  body: { type: PlatformType; name: string; identifier: string },
) {
  return management.platform.create(body, { project: project as ProjectId });
}

/** `PATCH /v1/platforms/{id}`: the name and the identifier; the type never changes. */
export function updatePlatform(
  project: string,
  id: PlatformId,
  body: { name: string; identifier: string },
) {
  return management.platform.update(id, body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/platforms/{id}`. */
export function deletePlatform(project: string, id: PlatformId) {
  return management.platform.delete(id, { project: project as ProjectId });
}

/** The type in words, for the table and the picker. */
export const platformTypeLabels: Record<PlatformType, string> = {
  web: "Web",
  ios: "iOS",
  android: "Android",
};

/** The hint and the placeholder of the identifier field, by type. */
export const identifierHelp: Record<
  PlatformType,
  { hint: string; placeholder: string }
> = {
  web: {
    hint: "Your web app's origin: http:// or https://, the host and an optional port. Any port works on localhost.",
    placeholder: "https://app.example.com",
  },
  ios: {
    hint: "Your iOS app's bundle id, such as com.example.app.",
    placeholder: "com.example.app",
  },
  android: {
    hint: "Your Android app's package name, such as com.example.app.",
    placeholder: "com.example.app",
  },
};

/** Whether a web origin travels unencrypted: `http://` on a host that is not the machine itself. */
export function isUnencrypted(type: PlatformType, identifier: string): boolean {
  if (type !== "web" || !identifier.startsWith("http://")) {
    return false;
  }
  const host = identifier.slice("http://".length).replace(/:\d+$/, "");
  return !(
    host === "localhost" ||
    host.endsWith(".localhost") ||
    host === "127.0.0.1" ||
    host === "[::1]"
  );
}
