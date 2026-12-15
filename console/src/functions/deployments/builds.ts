import { useInfiniteQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";

import type { FunctionBuild } from "@orvano/management";

import { longCalls, management } from "@/lib/api/transport";
import { useBuildLog as useSharedBuildLog } from "@/lib/build-log/use-build-log";

import { functionKey, functionsKey, inProject } from "../functions";

/** The cache key of a function's builds. */
export function buildsKey(project: string, name: string) {
  return [...functionKey(project, name), "builds"] as const;
}

/** The cache key of a function's deployments. */
export function deploymentsKey(project: string, name: string) {
  return [...functionKey(project, name), "deployments"] as const;
}

/** Whether a build is still queued or building. */
export function isActive(build: Pick<FunctionBuild, "status">): boolean {
  return build.status === "queued" || build.status === "building";
}

/**
 * `function_build.list`, newest first, 20 a page (spec 0068, AC-5). While a loaded build is active and the browser tab
 * is visible, it reads again every 3 seconds.
 */
export function useBuildsQuery(project: string, name: string) {
  return useInfiniteQuery({
    queryKey: buildsKey(project, name),
    queryFn: ({ pageParam, signal }) =>
      management.functionBuild.list(
        name,
        pageParam ? { cursor: pageParam, limit: 20 } : { limit: 20 },
        inProject(project, signal),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
    refetchInterval: (query) =>
      query.state.data?.pages.some((page) => page.data.some(isActive))
        ? 3_000
        : false,
  });
}

/**
 * Reads the function, its builds, its deployments and the function list again when a build ends: when `done` turns
 * true (the log sheet), or when a build seen queued or building is no longer (the builds list). A deploying build
 * changes the active deployment only when it ends, after the upload's own refresh (spec 0068 verify).
 */
export function useRefreshOnBuildEnd(
  project: string,
  name: string,
  watch: { builds?: readonly FunctionBuild[]; done?: boolean },
) {
  const client = useQueryClient();
  const running = useRef<ReadonlySet<FunctionBuild["id"]>>(new Set());
  const wasDone = useRef(watch.done ?? false);
  const { builds, done } = watch;
  useEffect(() => {
    let ended = false;
    if (builds) {
      const now = new Set(builds.filter(isActive).map((b) => b.id));
      ended = [...running.current].some((id) => !now.has(id));
      running.current = now;
    }
    if (done !== undefined) {
      ended ||= done && !wasDone.current;
      wasDone.current = done;
    }
    if (ended) {
      void client.invalidateQueries({ queryKey: functionKey(project, name) });
      void client.invalidateQueries({ queryKey: functionsKey(project) });
    }
  }, [builds, done, client, project, name]);
}

/** `function_deployment.list`, 20 a page (AC-7). */
export function useDeploymentsQuery(project: string, name: string) {
  return useInfiniteQuery({
    queryKey: deploymentsKey(project, name),
    queryFn: ({ pageParam, signal }) =>
      management.functionDeployment.list(
        name,
        pageParam ? { cursor: pageParam, limit: 20 } : { limit: 20 },
        inProject(project, signal),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `function_build.create` with the zip as `source` and `deploy`, through the long call transport (AC-4, AC-17). */
export function uploadBuild(
  project: string,
  name: string,
  file: File,
  deploy: boolean,
  signal: AbortSignal,
) {
  return longCalls.functionBuild.create(
    name,
    { source: file },
    { deploy },
    inProject(project, signal),
  );
}

/** `function_build.cancel` (AC-5). */
export function cancelBuild(project: string, name: string, build: string) {
  return management.functionBuild.cancel(name, build, inProject(project));
}

/** `function_build.delete` (AC-5). */
export function deleteBuild(project: string, name: string, build: string) {
  return management.functionBuild.delete(name, build, inProject(project));
}

/** `function_deployment.create` with `activate` (AC-5: Deploy on a succeeded build). */
export function deployBuild(project: string, name: string, build: string) {
  return management.functionDeployment.create(
    name,
    { build, activate: true },
    inProject(project),
  );
}

/** `function_deployment.activate` (AC-7). */
export function activateDeployment(
  project: string,
  name: string,
  deployment: string,
) {
  return management.functionDeployment.activate(
    name,
    deployment,
    inProject(project),
  );
}

/** `function_deployment.delete` (AC-7). */
export function deleteDeployment(
  project: string,
  name: string,
  deployment: string,
) {
  return management.functionDeployment.delete(
    name,
    deployment,
    inProject(project),
  );
}

/**
 * Follows a build's log (AC-6) through the shared reader in `src/lib/build-log/` (spec 0090, AC-7). Closing the
 * sheet (a new build, or `null`) aborts the read in flight.
 */
export function useBuildLog(
  project: string,
  name: string,
  build: string | null,
) {
  return useSharedBuildLog(
    build === null ? null : `${project}/${name}/${build}`,
    (read, signal) =>
      management.functionBuild.logs(
        name,
        build ?? "",
        read,
        inProject(project, signal),
      ),
    buildLogMissing,
  );
}

/** The codes that mean the build or its function is gone. */
const buildLogMissing = ["function_build.not_found", "function.not_found"];
