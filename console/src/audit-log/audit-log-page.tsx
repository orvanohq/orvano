"use client";

import { useQueryClient } from "@tanstack/react-query";
import { History, RefreshCw, SearchX } from "lucide-react";
import { useRouter, useSearchParams } from "next/navigation";
import { useEffect, useMemo, useRef, useState } from "react";
import type { AuditEvent } from "@orvano/management";
import { OrvanoApiError } from "orvano";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/empty-state";
import { PageHeader } from "@/components/page-header";
import { Button } from "@/components/ui/button";
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { useAllProjects } from "@/projects/projects";
import { auditLogItem } from "@/shell/nav";

import {
  auditEventsKey,
  useAuditEvent,
  useAuditEventsQuery,
} from "./audit-events";
import {
  AuditEventSheet,
  type FilterBy,
  type SheetState,
} from "./audit-event-sheet";
import { AuditFilterBar } from "./audit-filter-bar";
import { AuditTable } from "./audit-table";
import {
  addressOf,
  apiQueryOf,
  eventIdPattern,
  hasFilters,
  parseFilters,
  type AuditFilters,
} from "./filters";

const route = "/audit-log/";

const updatedFormat = new Intl.DateTimeFormat("en-US", {
  hour: "numeric",
  minute: "2-digit",
  second: "2-digit",
});

/**
 * `/console/audit-log/` (spec 0014, AC-16 to AC-20): every change on the instance, newest first, for admins. The
 * filters and the open event live in the page address, so a reload, the back button and a shared link show the same
 * list. Someone who is not an admin gets a message and the page makes no audit call.
 */
export function AuditLogPage() {
  const isAdmin = hasRole(useRole(), "admin");
  if (!isAdmin) {
    return (
      <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
        <PageHeader
          title={auditLogItem.title}
          description={auditLogItem.description}
        />
        <EmptyState icon={History} title="Only admins can read the audit log.">
          Ask an admin of this instance if you need to know who changed
          something.
        </EmptyState>
      </div>
    );
  }
  return <AdminAuditLog />;
}

function AdminAuditLog() {
  const router = useRouter();
  const params = useSearchParams();
  const client = useQueryClient();
  const { filters, errors } = useMemo(
    () => parseFilters(new URLSearchParams(params.toString())),
    [params],
  );
  const eventId = params.get("event");
  const valid = Object.keys(errors).length === 0;

  // A relative range is fixed to a start time once, when it is applied or Refresh is pressed (AC-19).
  const [resolvedAt, setResolvedAt] = useState(() => Date.now());
  const lastRange = useRef(filters.range);
  useEffect(() => {
    if (lastRange.current !== filters.range) {
      lastRange.current = filters.range;
      setResolvedAt(Date.now());
    }
  }, [filters.range]);
  const query = apiQueryOf(filters, resolvedAt);

  const list = useAuditEventsQuery(query, valid, eventId !== null);
  const projects = useAllProjects();
  const projectMap = useMemo(
    () =>
      projects.data
        ? new Map(projects.data.map((project) => [project.id, project]))
        : undefined,
    [projects.data],
  );

  const events = useMemo(
    () => list.data?.pages.flatMap((page) => page.data) ?? [],
    [list.data],
  );
  const eventValid = eventId !== null && eventIdPattern.test(eventId);
  const loaded = events.find((event) => event.id === eventId);
  const single = useAuditEvent(eventId, loaded, eventValid);
  const sheet: SheetState = !eventValid
    ? { kind: "missing" }
    : loaded
      ? { kind: "event", event: loaded }
      : single.data
        ? { kind: "event", event: single.data }
        : single.error instanceof OrvanoApiError && single.error.status === 404
          ? { kind: "missing" }
          : single.error
            ? {
                kind: "failed",
                error: single.error,
                retry: () => void single.refetch(),
              }
            : { kind: "loading" };

  // Closing the sheet gives focus back to the row that opened it, or to Refresh when that row is gone (AC-20).
  const linkRefs = useRef(new Map<string, HTMLAnchorElement>());
  const refreshRef = useRef<HTMLButtonElement>(null);
  const lastOpened = useRef<string | null>(null);
  useEffect(() => {
    if (eventId) {
      lastOpened.current = eventId;
    }
  }, [eventId]);

  // The filters the last navigation asked for, ahead of the address catching up.
  const latest = useRef(filters);
  useEffect(() => {
    latest.current = filters;
  }, [filters]);

  const navigate = (
    next: AuditFilters,
    event: string | null,
    mode: "push" | "replace",
  ) => {
    latest.current = next;
    if (next.range !== filters.range) {
      setResolvedAt(Date.now());
    }
    const url = route + addressOf(next, event);
    if (mode === "push") {
      router.push(url, { scroll: false });
    } else {
      router.replace(url, { scroll: false });
    }
  };

  const filterBy = (event: AuditEvent, by: FilterBy) => {
    const next: AuditFilters = { ...filters };
    if (by === "actor") {
      if (event.actor.id) {
        next.actor_id = event.actor.id;
        delete next.actor_type;
      } else {
        next.actor_type = event.actor.type;
        delete next.actor_id;
      }
    } else if (by === "target") {
      next.target_type = event.target.type;
      if (event.target.id) {
        next.target_id = event.target.id;
      } else {
        delete next.target_id;
      }
    } else if (event.request_id) {
      next.request_id = event.request_id;
    }
    lastOpened.current = null;
    navigate(next, null, "push");
  };

  const refresh = () => {
    if (filters.range) {
      setResolvedAt(Date.now());
    } else {
      void client.resetQueries({
        queryKey: [...auditEventsKey, query],
        exact: true,
      });
    }
  };

  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader
        title={auditLogItem.title}
        description={auditLogItem.description}
        actions={
          <>
            {list.dataUpdatedAt > 0 && (
              <p className="text-caption text-ink-muted">
                Updated{" "}
                <time dateTime={new Date(list.dataUpdatedAt).toISOString()}>
                  {updatedFormat.format(list.dataUpdatedAt)}
                </time>
              </p>
            )}
            <Button
              ref={refreshRef}
              variant="secondary"
              onClick={refresh}
              disabled={!valid || list.isFetching}
            >
              <RefreshCw aria-hidden="true" />
              Refresh
            </Button>
          </>
        }
      />
      <AuditFilterBar
        filters={filters}
        errors={errors}
        projects={projects.data}
        onChange={(changes) => {
          // Merge into the latest filters, not this render's: two quick changes (a blur, then Enter) both land.
          const next: AuditFilters = changes
            ? { ...latest.current, ...changes }
            : {};
          for (const key of Object.keys(next) as (keyof AuditFilters)[]) {
            if (next[key] === undefined || next[key] === "") {
              delete next[key];
            }
          }
          navigate(next, eventId, "replace");
        }}
      />
      {!valid ? (
        <p className="text-body text-ink-muted">
          Fix the highlighted filter to see events.
        </p>
      ) : list.isPending ? (
        <MembersLoading label="Loading audit events" />
      ) : list.isError ? (
        <LoadFailed error={list.error} retry={() => void list.refetch()} />
      ) : events.length === 0 ? (
        hasFilters(filters) ? (
          <EmptyState
            icon={SearchX}
            title="No events match these filters."
            action={
              <Button
                variant="secondary"
                onClick={() => navigate({}, null, "replace")}
              >
                Clear filters
              </Button>
            }
          >
            Try a wider time range or fewer filters.
          </EmptyState>
        ) : (
          <EmptyState icon={History} title="No events yet.">
            Every change on this instance shows here: who made it, what changed
            and when.
          </EmptyState>
        )
      ) : (
        <AuditTable
          events={events}
          projects={projectMap}
          hrefOf={(id) => route + addressOf(filters, id)}
          open={(id) => navigate(filters, id, "push")}
          openId={eventId}
          linkRefs={linkRefs}
          hasMore={list.hasNextPage}
          loadingMore={list.isFetchingNextPage}
          onLoadMore={() => void list.fetchNextPage()}
        />
      )}
      <AuditEventSheet
        open={eventId !== null}
        state={sheet}
        projects={projectMap}
        onClose={() => navigate(filters, null, "push")}
        onFilterBy={filterBy}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          const row = lastOpened.current
            ? linkRefs.current.get(lastOpened.current)
            : undefined;
          (row ?? refreshRef.current)?.focus();
        }}
      />
    </div>
  );
}
