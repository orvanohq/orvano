"use client";

import { useQuery } from "@tanstack/react-query";

import type { ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** How often the Connections section counts again while the page is visible (spec 0050, AC-12). */
export const statsInterval = 5_000;

/** `GET /v1/realtime/stats`: the project's live connections on the server that answered. TanStack stops the interval while the tab is hidden. */
export function useRealtimeStatsQuery(project: string) {
  return useQuery({
    queryKey: ["realtime-stats", project],
    queryFn: ({ signal }) =>
      management.realtimeStats.get({ signal, project: project as ProjectId }),
    refetchInterval: statsInterval,
    refetchIntervalInBackground: false,
    retry: false,
  });
}
