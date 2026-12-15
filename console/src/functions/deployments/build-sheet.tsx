import { useQuery } from "@tanstack/react-query";
import { useState } from "react";

import type { FunctionBuild } from "@orvano/management";

import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { LoadError } from "@/components/states/load-error";
import { management } from "@/lib/api/transport";

import { functionKey, inProject } from "../functions";
import { durationText, SafeText } from "../text";
import { BuildStatus } from "./build-status";
import { isActive, useBuildLog, useRefreshOnBuildEnd } from "./builds";
import { LogView } from "@/lib/build-log/log-view";
import { When } from "@/components/when";

/** `function_build.get` for the sheet's header, read again every 3 seconds while the build is active. */
function useBuild(project: string, name: string, build: string | null) {
  return useQuery({
    queryKey: [...functionKey(project, name), "build", build],
    queryFn: ({ signal }) =>
      management.functionBuild.get(
        name,
        build ?? "",
        inProject(project, signal),
      ),
    enabled: build !== null,
    retry: false,
    refetchInterval: (query) =>
      query.state.data && isActive(query.state.data) ? 3_000 : false,
  });
}

/**
 * The build log sheet at `?build=` (spec 0068, AC-6): the build's status, failure and times, and its log followed
 * live until done. Lines are escaped text (AC-16); the view follows the end unless the person scrolled up.
 */
export function BuildSheet({
  project,
  name,
  build,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  name: string;
  build: string | null;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const [shown, setShown] = useState(build);
  if (build !== null && build !== shown) {
    setShown(build);
  }
  const info = useBuild(project, name, build);
  const log = useBuildLog(project, name, build);
  useRefreshOnBuildEnd(project, name, { done: log.done });
  const notFound = log.notFound;

  return (
    <Sheet open={build !== null} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-3xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle className="font-mono break-all">
            {notFound ? "Build not found" : (shown ?? "Build")}
          </SheetTitle>
          <SheetDescription>
            {notFound
              ? `The function ${name} has no build with this ID. It may have been deleted.`
              : `A build of ${name} and its log.`}
          </SheetDescription>
        </SheetHeader>
        {!notFound && (
          <div className="flex min-h-0 flex-1 flex-col gap-4 px-4 pb-6">
            {info.data && <BuildFacts build={info.data} />}
            {info.isError && (
              <LoadError error={info.error} retry={() => void info.refetch()} />
            )}
            <LogView log={log} />
          </div>
        )}
      </SheetContent>
    </Sheet>
  );
}

/** A build failure reason in words (spec 0055, AC-7); an unknown one reads as a general failure beside its code. */
const failureWords: Readonly<Record<string, string>> = {
  exit_code: "A build step failed",
  timeout: "The build ran out of time",
  out_of_memory: "The build ran out of memory",
  disk_limit: "The build ran out of disk space",
  start_failed: "The build could not start",
  source_invalid: "The source breaks a rule",
  source_too_large: "The source is too large",
  source_missing: "The source is gone",
  runtime_unavailable: "The runtime is not available",
  queue_timeout: "The build waited too long for a free builder",
  executor_unavailable: "The sandbox could not be reached",
  interrupted: "The build was interrupted",
  internal: "Something went wrong in Orvano",
};

export function failureText(reason: string): string {
  return failureWords[reason] ?? "The build failed";
}

function BuildFacts({ build }: { build: FunctionBuild }) {
  return (
    <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 pt-4 text-small">
      <dt className="text-ink-muted">Status</dt>
      <dd>
        <BuildStatus status={build.status} />
      </dd>
      {build.failure && (
        <>
          <dt className="text-ink-muted">Failure</dt>
          <dd className="text-ink">
            {failureText(build.failure.reason)}
            {build.failure.exit_code !== null &&
              `, exit code ${build.failure.exit_code}`}{" "}
            <code className="font-mono text-mono-small text-ink-muted">
              <SafeText text={build.failure.reason} />
            </code>
          </dd>
        </>
      )}
      <dt className="text-ink-muted">Source</dt>
      <dd className="text-ink">{sourceText(build)}</dd>
      <dt className="text-ink-muted">Created</dt>
      <dd className="text-ink">
        <When value={build.created_at} />
      </dd>
      {build.duration_ms !== null && (
        <>
          <dt className="text-ink-muted">Duration</dt>
          <dd className="text-ink">{durationText(build.duration_ms)}</dd>
        </>
      )}
      <dt className="text-ink-muted">Deploys</dt>
      <dd className="text-ink">
        {build.deploy ? "Yes, when it succeeds" : "No"}
      </dd>
    </dl>
  );
}

/** Where a build's source came from (AC-5): an upload, or a GitHub push with its short commit. */
export function sourceText(build: Pick<FunctionBuild, "git">): string {
  if (!build.git) {
    return "Upload";
  }
  return `GitHub ${build.git.repository}@${build.git.branch} ${build.git.commit.slice(0, 7)}`;
}
