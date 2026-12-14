import { useQuery } from "@tanstack/react-query";

import type { ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The two windows the Overview offers (spec 0084, AC-12). */
export type UsageWindow = "24h" | "7d";

export const windowLabels: Record<UsageWindow, string> = {
  "24h": "Last 24 hours",
  "7d": "Last 7 days",
};

/**
 * Reads `window` from the page address: absent is `24h`, `7d` is the week, anything else is dropped (and named, so the
 * page can say so, as Logs does).
 */
export function readWindow(params: URLSearchParams): {
  window: UsageWindow;
  dropped: boolean;
} {
  const values = params.getAll("window");
  if (values.length === 0) {
    return { window: "24h", dropped: false };
  }
  if (values.length === 1 && (values[0] === "7d" || values[0] === "24h")) {
    return { window: values[0], dropped: false };
  }
  return { window: "24h", dropped: true };
}

/** The address of the Overview for a project and window: `window` only for 7 days. */
export function windowQuery(project: string, window: UsageWindow): string {
  const params = new URLSearchParams({ project });
  if (window === "7d") {
    params.set("window", "7d");
  }
  return params.toString();
}

/** The cache key of one project's usage for one window. */
export function usageKey(project: string, window: UsageWindow) {
  return ["usage", project, window] as const;
}

/**
 * `GET /v1/usage` (spec 0084, AC-6, AC-18): read again every 60 seconds while the tab is visible, and kept on screen
 * while another window of the same project loads, so the tiles never flash back to skeletons on a toggle. Another
 * project never shows the last one's figures: it starts from the loading state.
 */
export function useProjectUsageQuery(project: string, window: UsageWindow) {
  return useQuery({
    queryKey: usageKey(project, window),
    queryFn: ({ signal }) =>
      management.projectUsage.get(
        { window },
        { signal, project: project as ProjectId },
      ),
    refetchInterval: 60_000,
    refetchIntervalInBackground: false,
    placeholderData: (previous, previousQuery) =>
      previousQuery?.queryKey[1] === project ? previous : undefined,
    retry: false,
  });
}

/** `GET /v1/usage/projects` for one loaded page of project cards (spec 0084, AC-19), at most 100 IDs. */
export function useProjectUsageList(ids: readonly string[]) {
  return useQuery({
    queryKey: ["usage", "projects", ...ids],
    enabled: ids.length > 0,
    queryFn: ({ signal }) =>
      management.projectUsage.list({ project_ids: ids.join(",") }, { signal }),
    staleTime: 60_000,
    retry: false,
  });
}
