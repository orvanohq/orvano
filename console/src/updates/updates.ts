import { useQuery, type QueryClient } from "@tanstack/react-query";

import type { UpdateStatusReport } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** Every cached update status starts with this key. */
export const updatesKey = ["update-status"] as const;

/** The Instance settings section and the Projects notice read an answer up to an hour old (spec 0095, AC-4, AC-5). */
export const updatesMaxAge = 3600;

/** Where the Projects notice keeps the version an admin dismissed (AC-5). */
export const dismissedStorageKey = "orvano.update-notice.dismissed";

/** The releases page, linked when the server does not check (AC-4). */
export const releasesUrl = "https://github.com/orvanohq/orvano/releases";

const keyOf = (maxAge: number) => [...updatesKey, maxAge] as const;

/** `GET /v1/updates/status?max_age=`: the server reuses a check younger than `maxAge` seconds. Admins only; off otherwise. */
export function useUpdateStatusQuery(enabled: boolean) {
  return useQuery({
    queryKey: keyOf(updatesMaxAge),
    queryFn: ({ signal }) =>
      management.update.getStatus({ max_age: updatesMaxAge }, { signal }),
    enabled,
    staleTime: 5 * 60 * 1000,
    refetchOnWindowFocus: false,
    retry: false,
  });
}

/** "Check now": `max_age=0`, which the server runs at most once a minute; stored as the shared answer. */
export async function checkNow(
  client: QueryClient,
): Promise<UpdateStatusReport> {
  const report = await management.update.getStatus({ max_age: 0 });
  client.setQueryData(keyOf(updatesMaxAge), report);
  return report;
}

type Parsed = { core: [number, number, number]; pre: string[] };

function parse(version: string): Parsed | null {
  const match =
    /^v?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/.exec(
      version,
    );
  if (!match) {
    return null;
  }
  return {
    core: [Number(match[1]), Number(match[2]), Number(match[3])],
    pre: match[4] ? match[4].split(".") : [],
  };
}

/**
 * SemVer 2.0 precedence (spec 0095, AC-9): below zero when `left` comes first. A string that is not a version sorts
 * before every version, so a stored value that does not parse never hides a notice.
 */
export function compareVersions(left: string, right: string): number {
  const a = parse(left);
  const b = parse(right);
  if (!a || !b) {
    return (a ? 1 : 0) - (b ? 1 : 0);
  }
  for (let i = 0; i < 3; i++) {
    if (a.core[i] !== b.core[i]) {
      return a.core[i] < b.core[i] ? -1 : 1;
    }
  }
  if (a.pre.length === 0 || b.pre.length === 0) {
    return (a.pre.length === 0 ? 1 : 0) - (b.pre.length === 0 ? 1 : 0);
  }
  for (let i = 0; i < Math.min(a.pre.length, b.pre.length); i++) {
    const x = a.pre[i];
    const y = b.pre[i];
    const xNumeric = /^\d+$/.test(x);
    const yNumeric = /^\d+$/.test(y);
    if (xNumeric && yNumeric) {
      if (Number(x) !== Number(y)) {
        return Number(x) < Number(y) ? -1 : 1;
      }
    } else if (xNumeric !== yNumeric) {
      return xNumeric ? -1 : 1;
    } else if (x !== y) {
      return x < y ? -1 : 1;
    }
  }
  return Math.sign(a.pre.length - b.pre.length);
}

/** The version an admin dismissed the notice for, or null. */
export function readDismissed(): string | null {
  try {
    return window.localStorage.getItem(dismissedStorageKey);
  } catch {
    return null;
  }
}

/** Hides the notice until a version newer than `version` appears. */
export function writeDismissed(version: string) {
  try {
    window.localStorage.setItem(dismissedStorageKey, version);
  } catch {
    // Storage off (a private window): the notice comes back on the next visit.
  }
}

/** Whether the notice shows: an update exists and its version is newer than the one dismissed (AC-5). */
export function noticeShows(
  report: UpdateStatusReport | undefined,
  dismissed: string | null,
): report is UpdateStatusReport & {
  latest: NonNullable<UpdateStatusReport["latest"]>;
} {
  return (
    report?.status === "update_available" &&
    report.latest !== null &&
    (dismissed === null ||
      compareVersions(report.latest.version, dismissed) > 0)
  );
}

/** One sentence for each reason the status is unknown (AC-4). `check_off` has its own text with a link. */
export const unknownText: Record<string, string> = {
  not_a_release:
    "This is a development build, so it does not check for updates.",
  not_checked_yet:
    "The server has not checked for updates yet. It checks a few minutes after it starts.",
  check_failed:
    "The server could not check for updates yet. It tries again within the hour.",
  stale:
    "The server's last good check is more than a week old, so it may have missed an update.",
};

/** One sentence for the last check's error (AC-2). */
export const errorText: Record<string, string> = {
  unreachable: "The last check could not reach the release feed.",
  rate_limited:
    "GitHub limited the last check (it allows 60 an hour per address).",
  not_found: "The release feed was not found.",
  bad_answer: "The release feed sent an answer the server could not read.",
};
