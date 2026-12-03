"use client";

import Link from "next/link";
import { Fragment, type RefObject } from "react";

import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import type { ProjectBody } from "@/lib/api/types";

import { ActorLabel } from "./actor-label";
import {
  formatTimeParts,
  formatUtc,
  shortId,
  type AuditEvent,
} from "./audit-events";

/** The time with a break allowed only between the date and the clock. */
function TimeParts({ iso }: { iso: string }) {
  const [date, clock] = formatTimeParts(iso);
  return (
    <>
      <span className="whitespace-nowrap">{date}</span>{" "}
      <span className="whitespace-nowrap">{clock}</span>
    </>
  );
}

/**
 * Text that may wrap after each dot or underscore on a narrow screen (`account.` / `sign_in_` / `failed`); the text
 * itself is unchanged.
 */
function BreakAfterSeparators({ text }: { text: string }) {
  const parts = text.split(/(?<=[._])/);
  return parts.map((part, i) => (
    <Fragment key={i}>
      {part}
      {i < parts.length - 1 && <wbr />}
    </Fragment>
  ));
}

/** The Project cell: the current name, the ID and "deleted" when the project is gone, or "Instance". */
export function ProjectName({
  id,
  projects,
}: {
  id: string | null;
  projects: Map<string, ProjectBody> | undefined;
}) {
  if (!id) {
    return <span className="text-ink-muted">Instance</span>;
  }
  const project = projects?.get(id);
  if (project) {
    return <span className="text-ink">{project.name}</span>;
  }
  return (
    <span className="flex items-center gap-1.5 text-ink-muted">
      <span className="font-mono text-mono-small" title={id}>
        {shortId(id)}
      </span>
      {projects && <span>(deleted)</span>}
    </span>
  );
}

/**
 * The audit table (spec 0014, AC-16): Time, Actor, Action, Target and Project, newest first. Each row's action is a
 * real link to `?event=<id>`; a click anywhere else on the row does the same. Under 640px only Time, Actor and Action
 * show. "Load more" fetches the next 50, and a polite live region says how many rows show.
 */
export function AuditTable({
  events,
  projects,
  hrefOf,
  open,
  openId,
  linkRefs,
  hasMore,
  loadingMore,
  onLoadMore,
}: {
  events: AuditEvent[];
  projects: Map<string, ProjectBody> | undefined;
  hrefOf: (id: string) => string;
  open: (id: string) => void;
  openId: string | null;
  linkRefs: RefObject<Map<string, HTMLAnchorElement>>;
  hasMore: boolean;
  loadingMore: boolean;
  onLoadMore: () => void;
}) {
  return (
    <div className="flex flex-col gap-3">
      <TableScroll label="Audit events">
        <Table>
          <caption className="sr-only">
            Audit events, newest first. Choose an action to see the whole event.
          </caption>
          <TableHeader>
            <TableRow className="hover:bg-transparent">
              <TableHead scope="col" className="px-2 sm:px-3">
                Time
              </TableHead>
              <TableHead scope="col" className="px-2 sm:px-3">
                Actor
              </TableHead>
              <TableHead scope="col" className="px-2 sm:px-3">
                Action
              </TableHead>
              <TableHead scope="col" className="hidden sm:table-cell">
                Target
              </TableHead>
              <TableHead scope="col" className="hidden sm:table-cell">
                Project
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {events.map((event) => (
              <TableRow
                key={event.id}
                data-state={openId === event.id ? "selected" : undefined}
                onClick={() => open(event.id)}
                className="cursor-pointer data-[state=selected]:bg-brand-subtle"
              >
                <TableCell className="px-2 whitespace-normal text-ink-muted tabular-nums sm:px-3 sm:whitespace-nowrap">
                  <time
                    dateTime={event.occurred_at}
                    title={formatUtc(event.occurred_at)}
                  >
                    <TimeParts iso={event.occurred_at} />
                  </time>
                </TableCell>
                <TableCell className="max-w-32 px-2 whitespace-normal sm:max-w-64 sm:px-3 sm:whitespace-nowrap">
                  <ActorLabel actor={event.actor} />
                </TableCell>
                <TableCell className="px-2 whitespace-normal [overflow-wrap:anywhere] sm:px-3 sm:whitespace-nowrap sm:[overflow-wrap:normal]">
                  <Link
                    href={hrefOf(event.id)}
                    scroll={false}
                    ref={(node) => {
                      if (node) {
                        linkRefs.current.set(event.id, node);
                      } else {
                        linkRefs.current.delete(event.id);
                      }
                    }}
                    onClick={(click) => click.stopPropagation()}
                    className="rounded-sm font-mono text-mono-small text-ink outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
                  >
                    <BreakAfterSeparators text={event.action} />
                  </Link>
                </TableCell>
                <TableCell className="hidden text-ink-muted sm:table-cell">
                  <span className="flex items-center gap-1.5 whitespace-nowrap">
                    <span>{event.target.type}</span>
                    {event.target.id && (
                      <span
                        className="font-mono text-mono-small"
                        title={event.target.id}
                      >
                        {shortId(event.target.id)}
                      </span>
                    )}
                  </span>
                </TableCell>
                <TableCell className="hidden sm:table-cell">
                  <ProjectName id={event.project_id} projects={projects} />
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableScroll>
      <div className="flex items-center justify-between gap-4">
        <p aria-live="polite" className="text-caption text-ink-muted">
          {events.length === 1
            ? "Showing 1 event"
            : `Showing ${events.length} events`}
          {hasMore ? ", newest first. More are older." : "."}
        </p>
        {hasMore && (
          <Button
            variant="secondary"
            onClick={onLoadMore}
            disabled={loadingMore}
          >
            {loadingMore ? "Loading…" : "Load more"}
          </Button>
        )}
      </div>
    </div>
  );
}
