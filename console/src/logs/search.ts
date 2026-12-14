"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";

import type { LogListParams, ProjectId, RequestId } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** Entries a Search page asks for, on every page (spec 0071, AC-4). */
export const searchPageSize = 100;

/** The most pages a search shows: 1,000 entries (AC-4). */
export const maxSearchPages = 10;

/** `503` `logs.busy`: the one problem a search read retries by itself, once, after a second (AC-8). */
export function isBusy(error: unknown): boolean {
  return (
    error instanceof OrvanoApiError &&
    error.status === 503 &&
    error.code === "logs.busy"
  );
}

/** The query options every log read shares: no retry but one for `logs.busy`, no refetch on its own (AC-4). */
const quiet = {
  retry: (count: number, error: unknown) => count < 1 && isBusy(error),
  retryDelay: 1_000,
  staleTime: Infinity,
  gcTime: 60_000,
  refetchOnWindowFocus: false,
  refetchOnMount: false,
  refetchOnReconnect: false,
} as const;

/**
 * One search (AC-4): `log.list` with `params` (the resolved range and filters) and `limit` 100 on every page, then
 * `next_cursor` for each **Load more**. The key holds the parameters' text and `run`, a number the page raises for
 * **Refresh** and the cursor restart; when only `run` changed, the entries already shown stay until the new first page
 * answers.
 */
export function useLogSearch(
  project: string,
  params: Omit<LogListParams, "limit" | "cursor">,
  run: number,
  enabled: boolean,
) {
  const text = JSON.stringify(params);
  return useInfiniteQuery({
    queryKey: ["logs", project, text, run],
    queryFn: ({ pageParam, signal }) =>
      management.log.list(
        {
          ...params,
          limit: searchPageSize,
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { project: project as ProjectId, signal },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor ?? undefined,
    placeholderData: (previous, previousQuery) =>
      previousQuery?.queryKey[2] === text ? previous : undefined,
    enabled,
    ...quiet,
  });
}

/** `log.explain` for one request (AC-7): read once per request ID and `run`, never polled. */
export function useExplain(
  project: string,
  requestId: RequestId | null,
  run: number,
) {
  return useQuery({
    queryKey: ["log-explain", project, requestId, run],
    queryFn: ({ signal }) =>
      management.log.explain(requestId as RequestId, {
        project: project as ProjectId,
        signal,
      }),
    enabled: requestId !== null,
    ...quiet,
  });
}
