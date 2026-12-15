import { useQuery, type QueryClient } from "@tanstack/react-query";

import type { SetupCheckItem, SetupCheckReport } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** Every cached setup check answer starts with this key; a change to SMTP or the GitHub App invalidates it (AC-19). */
export const setupChecksKey = ["setup-checks"] as const;

/** The page reads answers at most 15 seconds old (spec 0091, AC-18); the Projects notice at most five minutes (AC-21). */
export const pageMaxAge = 15;
export const noticeMaxAge = 300;

const keyOf = (maxAge: number) => [...setupChecksKey, maxAge] as const;

/**
 * Set by `forgetSetupChecks`: the next read asks for a fresh run (`max_age=0`), since the server's own last run may
 * still be younger than `max_age` and predate the change (spec 0091 verify).
 */
let changedSinceLastRun = false;

/** `GET /v1/setup/checks?max_age=`: the server reuses a run younger than `maxAge` seconds. Admins only; off otherwise. */
export function useSetupChecksQuery(maxAge: number, enabled: boolean) {
  return useQuery({
    queryKey: keyOf(maxAge),
    queryFn: ({ signal }) => {
      const fresh = changedSinceLastRun;
      changedSinceLastRun = false;
      return management.setup.getChecks(
        { max_age: fresh ? 0 : maxAge },
        { signal },
      );
    },
    enabled,
    staleTime: maxAge * 1000,
    refetchOnWindowFocus: false,
    retry: false,
  });
}

/** "Check again": a fresh run (`max_age=0`), stored as the page's answer so the old rows stay until it lands. */
export async function checkAgain(
  client: QueryClient,
): Promise<SetupCheckReport> {
  const report = await management.setup.getChecks({ max_age: 0 });
  client.setQueryData(keyOf(pageMaxAge), report);
  void client.invalidateQueries({
    queryKey: keyOf(noticeMaxAge),
    refetchType: "none",
  });
  return report;
}

/** After a change that a check reads (SMTP saved or removed, the GitHub App made or removed). */
export function forgetSetupChecks(client: QueryClient) {
  changedSinceLastRun = true;
  void client.invalidateQueries({ queryKey: setupChecksKey });
}

/** The row titles are the console's own (spec 0091, *Console*), by check ID. */
export const checkTitles: Record<string, string> = {
  domain: "Domain",
  https: "HTTPS",
  function_runner: "Function runner",
  database: "Database and backups",
  admin: "Admin account",
  smtp: "Email (SMTP)",
  sites_dns: "Wildcard DNS for sites",
  github: "GitHub deploys",
};

export type CheckStatus = "passed" | "attention" | "optional";

export const statusWords: Record<CheckStatus, string> = {
  passed: "Passed",
  attention: "Needs attention",
  optional: "Optional",
};

export function statusOf(check: SetupCheckItem): CheckStatus {
  return check.status === "passed" || check.status === "optional"
    ? check.status
    : "attention";
}

/** Reasons a fresh run may change on its own (DNS, a restart), so their rows offer Check again (AC-18). */
const recheckable = new Set([
  "no_records",
  "lookup_failed",
  "points_elsewhere",
  "unreachable",
  "loopback",
  "untrusted",
  "expiring",
  "waiting_for_domain",
  "no_wildcard",
  "executor_unreachable",
  "docker_unreachable",
  "check_failed",
]);

export function offersCheckAgain(check: SetupCheckItem): boolean {
  return statusOf(check) === "attention" && recheckable.has(check.reason);
}

/** The docs section for a check: `https://orvano.dev/docs/start/setup-check/#<id>` with `_` as `-` (AC-19). */
export function docsHref(id: string): string {
  return `https://orvano.dev/docs/start/setup-check/#${id.replaceAll("_", "-")}`;
}

/** A record as one line: name, type and value, the way a DNS panel lists them. */
export function recordLine(record: SetupCheckItem["records"][number]): string {
  return `${record.name}   ${record.type}   ${record.value}`;
}

/** "<passed> of <required> required checks passed". */
export function progressText(report: SetupCheckReport): string {
  return `${report.passed} of ${report.required} required ${report.required === 1 ? "check" : "checks"} passed`;
}

/** How many required checks need attention, for the Projects notice (AC-21). */
export function attentionCount(report: SetupCheckReport): number {
  return report.checks.filter(
    (check) => check.required && statusOf(check) === "attention",
  ).length;
}
