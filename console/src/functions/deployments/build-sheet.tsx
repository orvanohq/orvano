"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowDown } from "lucide-react";
import { useLayoutEffect, useRef, useState } from "react";

import type { FunctionBuild } from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { LoadFailed } from "@/members/members-table";
import { management } from "@/lib/api/transport";
import { formatDate } from "@/storage/landing";

import { functionKey, inProject } from "../functions";
import { durationText, SafeText } from "../text";
import { BuildStatus } from "./build-status";
import {
  isActive,
  maxLogLines,
  useBuildLog,
  useRefreshOnBuildEnd,
} from "./builds";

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
              <LoadFailed
                error={info.error}
                retry={() => void info.refetch()}
              />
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
      <dd className="text-ink">{formatDate(build.created_at)}</dd>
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

function LogView({ log }: { log: ReturnType<typeof useBuildLog> }) {
  const box = useRef<HTMLDivElement>(null);
  const [atEnd, setAtEnd] = useState(true);

  useLayoutEffect(() => {
    const el = box.current;
    if (el && atEnd) {
      el.scrollTop = el.scrollHeight;
    }
  }, [log.lines, atEnd]);

  const status = log.error
    ? "Stopped following: the log could not be read."
    : log.done
      ? "The build has finished."
      : "Following the build log.";

  return (
    <section
      className="flex min-h-0 flex-1 flex-col gap-2"
      aria-label="Build log"
    >
      <div className="flex items-center gap-2">
        <h3 className="flex-1 text-body-strong text-ink">Log</h3>
        <p role="status" className="text-small text-ink-muted">
          {status}
        </p>
        {!atEnd && (
          <Button
            variant="secondary"
            size="sm"
            onClick={() => {
              setAtEnd(true);
              box.current?.focus();
            }}
          >
            <ArrowDown aria-hidden="true" data-icon="inline-start" />
            Jump to end
          </Button>
        )}
      </div>
      {log.dropped > 0 && (
        <p className="text-small text-ink-muted">
          The first {log.dropped.toLocaleString()} lines are hidden; the sheet
          keeps the last {maxLogLines.toLocaleString()}.
        </p>
      )}
      <div
        ref={box}
        tabIndex={0}
        aria-label="Build log lines"
        onScroll={(event) => {
          const el = event.currentTarget;
          setAtEnd(el.scrollHeight - el.scrollTop - el.clientHeight < 24);
        }}
        className="min-h-48 flex-1 overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring"
      >
        {log.lines.length === 0 ? (
          <p className="text-ink-muted">
            {log.done
              ? "The build wrote no log."
              : "Waiting for the first line…"}
          </p>
        ) : (
          <ol>
            {log.lines.map((line) => (
              <li
                key={line.seq}
                className="flex gap-3 whitespace-pre-wrap break-all"
              >
                <span className="w-12 shrink-0 text-ink-muted select-none">
                  {line.stream === "stderr"
                    ? "err"
                    : line.stream === "system"
                      ? "orvano"
                      : "out"}
                </span>
                <span
                  className={line.stream === "system" ? "italic" : undefined}
                >
                  <SafeText text={line.text} />
                </span>
              </li>
            ))}
          </ol>
        )}
      </div>
      {log.truncated && (
        <p className="text-small text-ink-muted">
          The log was cut at its size limit.
        </p>
      )}
      {Boolean(log.error) && <LoadFailed error={log.error} retry={log.retry} />}
    </section>
  );
}
