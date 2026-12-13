"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import type {
  CreateFunctionRequest,
  FunctionInfo,
  FunctionRuntime,
  ProjectId,
  UpdateFunctionRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The call options every functions call sends: the project as `Orvano-Project` (spec 0012). */
export function inProject(project: string, signal?: AbortSignal) {
  return { project: project as ProjectId, signal };
}

/** The cache key of a project's function list (spec 0068, AC-1). */
export function functionsKey(project: string) {
  return ["functions", project] as const;
}

/** The cache key of one function and everything under it (builds, deployments, runs, triggers, link). */
export function functionKey(project: string, name: string) {
  return ["function", project, name] as const;
}

/** The cache key of one function's own record (`function.get`). */
export function functionInfoKey(project: string, name: string) {
  return [...functionKey(project, name), "info"] as const;
}

/** `function.list`, 50 a page, by name (AC-1). */
export function useFunctionsQuery(project: string) {
  return useInfiniteQuery({
    queryKey: functionsKey(project),
    queryFn: ({ pageParam, signal }) =>
      management.function.list(
        pageParam ? { cursor: pageParam, limit: 50 } : { limit: 50 },
        inProject(project, signal),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** Every loaded item of an infinite list, in order. */
export function loaded<T>(pages: { data: readonly T[] }[] | undefined): T[] {
  return pages?.flatMap((page) => page.data) ?? [];
}

/** `function.get` (AC-3). While a build is active it reads again every 3 seconds, so the state stays current. */
export function useFunction(project: string, name: string) {
  return useQuery({
    queryKey: functionInfoKey(project, name),
    queryFn: ({ signal }) =>
      management.function.get(name, inProject(project, signal)),
    retry: false,
    refetchInterval: (query) => (isBuilding(query.state.data) ? 3_000 : false),
  });
}

/** `function_runtime.list`: the runtime catalog, which changes only with a release. */
export function useRuntimes(project: string) {
  return useQuery({
    queryKey: ["function-runtimes", project],
    queryFn: ({ signal }) =>
      management.functionRuntime.list(inProject(project, signal)),
    staleTime: Infinity,
    retry: false,
  });
}

/** A runtime's name for the list and header, or its ID when the catalog does not know it. */
export function runtimeName(
  runtimes: readonly FunctionRuntime[] | undefined,
  id: string,
): string {
  return runtimes?.find((r) => r.id === id)?.name ?? id;
}

/** `function.create` (AC-2). */
export function createFunction(project: string, body: CreateFunctionRequest) {
  return management.function.create(body, inProject(project));
}

/** `function.update` with only what changed (AC-11). */
export function updateFunction(
  project: string,
  name: string,
  body: UpdateFunctionRequest,
) {
  return management.function.update(name, body, inProject(project));
}

/** `function.delete` (AC-11). */
export function deleteFunction(project: string, name: string) {
  return management.function.delete(name, inProject(project));
}

/** Whether the function's newest build is still queued or building. */
export function isBuilding(fn: FunctionInfo | undefined): boolean {
  const status = fn?.latest_build?.status;
  return status === "queued" || status === "building";
}

/** A function's state in words (AC-1): never shown by colour alone. */
export type FunctionState = "live" | "building" | "failed" | "not-deployed";

export function functionState(fn: FunctionInfo): FunctionState {
  if (isBuilding(fn)) {
    return "building";
  }
  if (fn.active_deployment) {
    return "live";
  }
  if (fn.latest_build?.status === "failed") {
    return "failed";
  }
  return "not-deployed";
}

export const stateText: Record<FunctionState, string> = {
  live: "Live",
  building: "Building",
  failed: "Last build failed",
  "not-deployed": "Not deployed",
};

/** The server's function name rule (spec 0055, AC-5). */
export const functionNamePattern = /^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$/;

/** The function's HTTP address (AC-3): the console is served by the instance host, so its origin is the host's. */
export function functionUrl(project: string, name: string): string {
  return `${window.location.origin}/fn/${project}/${name}`;
}
