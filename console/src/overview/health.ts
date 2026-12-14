import type { HealthIssue, ProjectHealth } from "@orvano/management";

import { defaultFilters, filtersQuery, type LogFilters } from "@/logs/filters";
import { pages } from "@/router/pages";
import { projectHref } from "@/shell/project-id";

import { formatFull, formatShare } from "./format";

/** The docs page for custom domains; the console has no domains page yet (spec 0084, AC-15). */
export const customDomainsDocs =
  "https://orvano.dev/docs/sites/custom-domains/";

/**
 * The Logs page for the last day's errors of one service (spec 0084, AC-14), built with the Logs page's own
 * `filtersQuery` (spec 0071), so the link always matches what that page reads.
 */
export function errorLogsHref(
  project: string,
  service: NonNullable<LogFilters["service"]>,
): string {
  return `${pages.logs.path}?${filtersQuery(project, {
    ...defaultFilters,
    service,
    level: "error",
    range: "24h",
  })}`;
}

/** One issue in words (spec 0084, AC-15), shared by the Overview and the Projects page cards. */
export function issueText(issue: HealthIssue): string {
  switch (issue.kind) {
    case "failing_webhooks":
      return `${formatFull(issue.count)} failing ${issue.count === 1 ? "webhook" : "webhooks"}`;
    case "failing_domains":
      return `${formatFull(issue.count)} failing custom ${issue.count === 1 ? "domain" : "domains"}`;
    case "error_rate": {
      const requests = issue.requests ?? 0;
      return requests > 0
        ? `High error rate: ${formatShare(issue.count, requests)} of ${formatFull(requests)} requests in the last two hours`
        : "High error rate";
    }
    default:
      return issue.kind.replaceAll("_", " ");
  }
}

/** Where an issue's link goes: the Webhooks page, the custom domains docs, or the Logs page's errors. */
export function issueHref(issue: HealthIssue, project: string): string | null {
  switch (issue.kind) {
    case "failing_webhooks":
      return projectHref(pages.webhooks.path, project);
    case "failing_domains":
      return customDomainsDocs;
    case "error_rate":
      return errorLogsHref(project, "api");
    default:
      return null;
  }
}

/** A card's one health line (spec 0084, AC-19): `Healthy`, or the first issue's words and "and N more". */
export function healthSummary(health: ProjectHealth): {
  status: "success" | "warning";
  text: string;
} {
  const [first, ...rest] = health.issues;
  if (!first) {
    return { status: "success", text: "Healthy" };
  }
  return {
    status: "warning",
    text:
      rest.length > 0
        ? `${issueText(first)} and ${rest.length} more`
        : issueText(first),
  };
}
