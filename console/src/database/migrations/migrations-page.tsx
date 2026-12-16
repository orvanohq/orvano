import { useQueryClient } from "@tanstack/react-query";
import { History, Loader2 } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { Link, useRouter, useSearchParams } from "@/router/navigation";
import { useEffect, useMemo, useRef } from "react";

import type { Migration, ProjectId } from "@orvano/management";

import { ActorLabel } from "@/audit-log/actor-label";
import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { Badge } from "@/components/ui/badge";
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
import { management } from "@/lib/api/transport";
import { cn } from "@/lib/utils";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { useGuardedProjectId } from "@/shell/project-guard";

import { WarningBadge } from "../review/change-lines";
import { focusHeading, headingId } from "../review/use-migration-flow";
import { useDatabaseName } from "../database-name";
import { migrationsHref } from "../routes";
import { databaseKey, migrationKey } from "../schema";
import { ReadOnlyNote } from "../table-page";

import { MigrationSheet, type MigrationSheetState } from "./migration-sheet";
import {
  migrationIdPattern,
  parseStatus,
  statusBadge,
  statusFilterLabels,
  statusFilters,
  useMigration,
  useMigrations,
  type StatusFilter,
} from "./migrations";
import { When } from "@/components/when";

/**
 * The Migrations page (spec 0034, AC-14, AC-15): every migration newest first, filtered by `status` in the address,
 * 25 a page; `?migration=` opens one in a side sheet.
 */
export function MigrationsPage() {
  const project = useGuardedProjectId();
  const database = useDatabaseName();
  const params = useSearchParams();
  const router = useRouter();
  const client = useQueryClient();
  const canChange = hasRole(useRole(), "developer");
  const status = parseStatus(params.get("status"));
  const migrationId = params.get("migration");

  const list = useMigrations(project, database, status);
  const migrations = useMemo(
    () => list.data?.pages.flatMap((page) => page.data) ?? [],
    [list.data],
  );
  const idValid = migrationId !== null && migrationIdPattern.test(migrationId);
  const loaded = migrations.find((m) => m.id === migrationId);
  const single = useMigration(
    project,
    database,
    migrationId,
    idValid && !loaded,
  );
  const sheet: MigrationSheetState = !idValid
    ? { kind: "missing" }
    : loaded
      ? { kind: "migration", migration: loaded }
      : single.data
        ? { kind: "migration", migration: single.data }
        : single.error instanceof OrvanoApiError && single.error.status === 404
          ? { kind: "missing" }
          : single.error
            ? {
                kind: "failed",
                error: single.error,
                retry: () => void single.refetch(),
              }
            : { kind: "loading" };

  // Closing the sheet gives focus back to the row that opened it, or to the heading (a deep link, AC-15).
  const rowLinks = useRef(new Map<string, HTMLAnchorElement>());
  const lastOpened = useRef<string | null>(null);
  useEffect(() => {
    if (migrationId) {
      lastOpened.current = migrationId;
    }
  }, [migrationId]);

  const filterValue = (s: StatusFilter) => (s === "all" ? undefined : s);
  const hrefOf = (id: string | null, s: StatusFilter = status) =>
    migrationsHref(project, database, {
      status: filterValue(s),
      migration: id ?? undefined,
    });

  const discard = async (migration: Migration) => {
    try {
      await management.migration.discard(database, migration.id, {
        project: project as ProjectId,
      });
    } finally {
      void client.invalidateQueries({
        queryKey: databaseKey(project, database),
      });
    }
    client.removeQueries({
      queryKey: migrationKey(project, database, migration.id),
    });
    router.push(hrefOf(null), { scroll: false });
  };

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-col">
        <p className="text-caption font-medium text-ink-muted">Database</p>
        <h1
          id={headingId}
          tabIndex={-1}
          className="text-h1 font-medium text-ink outline-none"
        >
          Migrations
        </h1>
        <p className="text-body text-ink-muted">
          Every change to the{" "}
          <span className="font-mono text-mono text-ink">{database}</span>{" "}
          database&apos;s schema, with its SQL. Plans made by the CLI or an
          agent wait here until someone applies them.
        </p>
      </header>
      {!canChange && <ReadOnlyNote />}

      <nav aria-label="Filter by status">
        <ul className="flex flex-wrap gap-1">
          {statusFilters.map((s) => {
            const current = s === status;
            return (
              <li key={s}>
                <Link
                  href={hrefOf(null, s)}
                  scroll={false}
                  aria-current={current ? "page" : undefined}
                  className={cn(
                    "inline-flex h-8 items-center rounded-md border px-3 text-body outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2",
                    current
                      ? "border-brand bg-brand-subtle font-medium text-brand-ink"
                      : "border-border text-ink hover:bg-surface-subtle",
                  )}
                >
                  {statusFilterLabels[s]}
                </Link>
              </li>
            );
          })}
        </ul>
      </nav>

      {list.isPending ? (
        <TableSkeleton label="Loading the migrations" />
      ) : list.isError ? (
        <LoadError error={list.error} retry={() => void list.refetch()} />
      ) : migrations.length === 0 ? (
        status === "all" ? (
          <EmptyState icon={History} title="No migrations yet">
            Each change to a table is planned as a migration. It shows here with
            its SQL once it is planned.
          </EmptyState>
        ) : (
          <EmptyState
            icon={History}
            title="No migrations match"
            action={
              <Button variant="secondary" asChild>
                <Link href={hrefOf(null, "all")} scroll={false}>
                  Show all
                </Link>
              </Button>
            }
          >
            No migration has the status {statusFilterLabels[status]}.
          </EmptyState>
        )
      ) : (
        <>
          <TableScroll label="Migrations">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Version</TableHead>
                  <TableHead>Migration</TableHead>
                  <TableHead>Tables</TableHead>
                  <TableHead>Status</TableHead>
                  <TableHead>Planned</TableHead>
                  <TableHead>Applied</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {migrations.map((migration) => (
                  <MigrationRow
                    key={migration.id}
                    migration={migration}
                    href={hrefOf(migration.id)}
                    selected={migration.id === migrationId}
                    linkRef={(element) => {
                      if (element) {
                        rowLinks.current.set(migration.id, element);
                      } else {
                        rowLinks.current.delete(migration.id);
                      }
                    }}
                  />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {list.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={list.isFetchingNextPage}
              onClick={() => void list.fetchNextPage()}
            >
              {list.isFetchingNextPage && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Load more
            </Button>
          )}
        </>
      )}

      <MigrationSheet
        open={migrationId !== null}
        state={sheet}
        canChange={canChange}
        onClose={() => router.push(hrefOf(null), { scroll: false })}
        onDiscard={discard}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          const row = lastOpened.current
            ? rowLinks.current.get(lastOpened.current)
            : undefined;
          if (row?.isConnected) {
            row.focus();
          } else {
            focusHeading();
          }
        }}
      />
    </div>
  );
}

function MigrationRow({
  migration,
  href,
  selected,
  linkRef,
}: {
  migration: Migration;
  href: string;
  selected: boolean;
  linkRef: (element: HTMLAnchorElement | null) => void;
}) {
  const status = statusBadge(migration);
  return (
    <TableRow data-state={selected ? "selected" : undefined}>
      <TableCell className="text-ink">
        {migration.version ?? (
          <span className="text-ink-muted">Not applied</span>
        )}
      </TableCell>
      <TableCell>
        <Link
          ref={linkRef}
          href={href}
          scroll={false}
          className="rounded-sm text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
        >
          {migration.description ?? "No description"}
        </Link>
      </TableCell>
      <TableCell className="font-mono text-mono-small text-ink">
        {migration.tables.join(", ")}
      </TableCell>
      <TableCell>
        <span className="flex flex-wrap gap-1">
          <Badge variant={status.variant}>{status.label}</Badge>
          {migration.destructive && <WarningBadge kind="destructive" />}
        </span>
      </TableCell>
      <TableCell>
        <ActorLabel actor={migration.planned_by} />
        <When
          value={migration.created_at}
          className="block text-caption text-ink-muted"
        />
      </TableCell>
      <TableCell>
        {migration.applied_by && migration.applied_at ? (
          <>
            <ActorLabel actor={migration.applied_by} />
            <When
              value={migration.applied_at}
              className="block text-caption text-ink-muted"
            />
          </>
        ) : (
          <span className="text-ink-muted">Not applied</span>
        )}
      </TableCell>
    </TableRow>
  );
}
