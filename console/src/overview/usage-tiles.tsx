import type { ReactNode } from "react";

import type { ProjectUsage } from "@orvano/management";

import { Link } from "@/router/navigation";
import { formatBytes } from "@/storage/sizes";

import { formatCount, formatFull, formatShare } from "./format";
import { errorLogsHref } from "./health";
import { windowLabels, type UsageWindow } from "./usage";

const linkClass =
  "rounded-sm text-small text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2";

/** One labelled figure (spec 0084, AC-12): the number in `tabular-nums`, the full number in its accessible text. */
function Tile({
  label,
  window,
  value,
  children,
}: {
  label: string;
  window: UsageWindow | null;
  /** The figure, or `null` before the first measure. */
  value: { text: string; spoken: string } | null;
  children?: ReactNode;
}) {
  const name = window
    ? `${label}, ${windowLabels[window].toLowerCase()}`
    : label;
  return (
    <div
      role="group"
      aria-label={label}
      className="flex min-w-0 flex-col gap-1 rounded-lg border border-border bg-surface p-4"
    >
      <h3 className="text-small text-ink-muted">{label}</h3>
      {value === null ? (
        <>
          <p className="text-h3 text-ink">Not counted yet</p>
          <p className="text-small text-ink-muted">
            The first count arrives within 5 minutes.
          </p>
        </>
      ) : (
        <p className="text-h2 text-ink tabular-nums">
          <span aria-hidden="true">{value.text}</span>
          <span className="sr-only">
            {name}: {value.spoken}
          </span>
        </p>
      )}
      {children}
    </div>
  );
}

function count(value: number) {
  return { text: formatCount(value), spoken: formatFull(value) };
}

/** The five tiles of the Overview (spec 0084, AC-12, AC-14). */
export function UsageTiles({
  usage,
  window,
  project,
}: {
  usage: ProjectUsage;
  window: UsageWindow;
  project: string;
}) {
  const logsWording =
    window === "7d" ? "the last 24 hours of errors" : "errors";
  return (
    <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-5">
      <Tile label="Requests" window={window} value={count(usage.requests)} />
      <Tile label="Errors" window={window} value={count(usage.errors)}>
        {usage.requests > 0 && (
          <p className="text-small text-ink-muted tabular-nums">
            {formatShare(usage.errors, usage.requests)} of requests
          </p>
        )}
        {usage.errors > 0 && (
          <Link href={errorLogsHref(project, "api")} className={linkClass}>
            View {logsWording} in Logs
          </Link>
        )}
      </Tile>
      <Tile
        label="Function runs"
        window={window}
        value={count(usage.function_runs)}
      >
        {usage.function_failures > 0 && (
          <Link
            href={errorLogsHref(project, "functions")}
            className={linkClass}
          >
            {formatFull(usage.function_failures)} failed
            <span className="sr-only">
              , view{" "}
              {window === "7d"
                ? "the last 24 hours of failed runs"
                : "failed runs"}{" "}
              in Logs
            </span>
          </Link>
        )}
      </Tile>
      <Tile
        label="Users"
        window={null}
        value={usage.users && count(usage.users.total)}
      >
        {usage.users && (
          <p className="text-small text-ink-muted tabular-nums">
            {formatFull(usage.users.active)} active in the{" "}
            {windowLabels[window].toLowerCase()}
          </p>
        )}
      </Tile>
      <Tile
        label="Storage"
        window={null}
        value={
          usage.storage && {
            text: formatBytes(usage.storage.bytes),
            spoken: formatBytes(usage.storage.bytes),
          }
        }
      >
        {usage.storage && (
          <p className="text-small text-ink-muted tabular-nums">
            {formatFull(usage.storage.files)}{" "}
            {usage.storage.files === 1 ? "file" : "files"}
          </p>
        )}
      </Tile>
    </div>
  );
}

/** Five skeleton tiles while the first answer loads. */
export function UsageTilesLoading() {
  return (
    <div aria-busy="true" className="contents">
      <span role="status" className="sr-only">
        Loading the usage
      </span>
      <div
        aria-hidden="true"
        className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-5"
      >
        {[0, 1, 2, 3, 4].map((tile) => (
          <div
            key={tile}
            className="flex flex-col gap-2 rounded-lg border border-border bg-surface p-4"
          >
            <div className="h-4 w-1/2 animate-pulse rounded-sm bg-surface-subtle motion-reduce:animate-none" />
            <div className="h-7 w-2/3 animate-pulse rounded-sm bg-surface-subtle motion-reduce:animate-none" />
          </div>
        ))}
      </div>
    </div>
  );
}
