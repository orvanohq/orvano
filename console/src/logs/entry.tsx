"use client";

import { Info } from "lucide-react";
import Link from "next/link";

import type { LogEntry } from "@orvano/management";

import { formatTime, formatUtc } from "@/audit-log/audit-events";
import { CopyButton } from "@/components/copy-button";
import { Button } from "@/components/ui/button";
import { functionHref } from "@/functions/routes";
import { SafeText } from "@/functions/text";
import { functionsNav } from "@/shell/nav";

import { serviceLabels } from "./filters";

/** What an entry row needs from the page: the function names and the actions. */
export type EntryContext = {
  project: string;
  /** Function names by `fnc_` ID; an ID it does not hold shows as the ID. */
  names: ReadonlyMap<string, string>;
  /** Sets the request ID filter (AC-5: **Show this request**). */
  showRequest: (requestId: string) => void;
  /** Opens the details sheet for the entry, from the button `opener`. */
  openDetails: (entry: LogEntry, opener: HTMLElement) => void;
};

/** A service in words, or its own name when the console does not know it. */
export function serviceText(service: string): string {
  return serviceLabels[service] ?? service;
}

/** An `api` entry's call as text: "POST /v1/... 404 · 12 ms" (AC-5). */
export function callText(entry: LogEntry): string | null {
  if (!entry.method && !entry.route) {
    return null;
  }
  const parts = [entry.method, entry.route, entry.status]
    .filter((part) => part !== null && part !== undefined)
    .join(" ");
  return entry.duration_ms === null
    ? parts
    : `${parts} · ${entry.duration_ms} ms`;
}

/** The function's name as a link to its page, or its ID as text when the list does not know it. */
export function FunctionName({
  project,
  id,
  names,
}: {
  project: string;
  id: string;
  names: ReadonlyMap<string, string>;
}) {
  const name = names.get(id);
  if (!name) {
    return <span>{id}</span>;
  }
  return (
    <Link
      href={functionHref(functionsNav.deployments.route, project, name)}
      className="text-brand-ink underline underline-offset-2"
    >
      {name}
    </Link>
  );
}

/** One log entry, the same in Search and Live (spec 0071, AC-5). */
export function EntryRow({
  entry,
  context,
}: {
  entry: LogEntry;
  context: EntryContext;
}) {
  const call = callText(entry);
  const time = formatTime(entry.at);
  return (
    <li className="flex flex-col gap-1 p-2">
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-ink-muted">
        <time dateTime={entry.at} title={formatUtc(entry.at)}>
          {time}
        </time>
        <span>{entry.level}</span>
        <span>{serviceText(entry.service)}</span>
        {entry.function_id && (
          <FunctionName
            project={context.project}
            id={entry.function_id}
            names={context.names}
          />
        )}
        {entry.stream && <span>{entry.stream}</span>}
        {call && <span className="text-ink">{call}</span>}
        {entry.error_code && (
          <span className="text-ink">{entry.error_code}</span>
        )}
        {entry.request_id && (
          <span className="inline-flex items-center gap-1">
            {entry.request_id}
            <CopyButton
              value={entry.request_id}
              label={`Copy the request ID ${entry.request_id}`}
            />
          </span>
        )}
      </div>
      <p className="line-clamp-6 whitespace-pre-wrap break-all text-ink">
        <SafeText text={entry.message} />
      </p>
      <div className="flex flex-wrap gap-2">
        {entry.request_id && (
          <Button
            type="button"
            variant="ghost"
            size="sm"
            aria-label={`Show this request ${entry.request_id}`}
            onClick={() => context.showRequest(entry.request_id ?? "")}
          >
            Show this request
          </Button>
        )}
        <Button
          type="button"
          variant="ghost"
          size="sm"
          aria-label={`Details of the entry at ${time}`}
          onClick={(event) => context.openDetails(entry, event.currentTarget)}
        >
          <Info aria-hidden="true" data-icon="inline-start" />
          Details
        </Button>
      </div>
    </li>
  );
}
