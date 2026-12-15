import { DatabaseBackup, History, Plus, SquareTerminal } from "lucide-react";
import { Link, usePathname, useSearchParams } from "@/router/navigation";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { databaseNav, normalisePath } from "@/shell/nav";

import { Estimate } from "./estimate";
import { NewTableDialog } from "./new-table-dialog";
import { backupsHref, tableHref, migrationsHref, sqlHref } from "./routes";
import { useSchema } from "./schema";
import { estimatesOf, useTableStats } from "./stats";
import { EmptyLine } from "@/components/states/empty-line";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";

/**
 * The table panel of every Database page (spec 0034, AC-1; the `TableEditor` mockup's left column): the tables, New
 * table for developers, the Migrations link, the SQL console link for developers (spec 0039, AC-20), the Backups link
 * (spec 0092, AC-21), the schema version and the note. It sits in the shell's panel column, or below 1024px in the picker's sheet (spec 0074).
 */
export function TablePanel({ project }: { project: string }) {
  const schema = useSchema(project);
  const path = normalisePath(usePathname());
  const current = useSearchParams().get("table");
  const canChange = hasRole(useRole(), "developer");
  const [creating, setCreating] = useState(false);
  const newButton = useRef<HTMLButtonElement>(null);
  const onMigrations = path === databaseNav.migrations.route;
  const onSql = path === databaseNav.sql.route;
  const onBackups = path === databaseNav.backups.route;
  const tables = schema.data?.tables ?? [];
  const estimates = estimatesOf(useTableStats(project).data);

  return (
    <nav aria-label="Tables" className="flex flex-col gap-1 px-2 py-4">
      <div className="flex h-8 items-center gap-2 px-2">
        <h2 className="flex-1 text-caption font-medium text-ink-muted">
          Tables
        </h2>
        {canChange && (
          <Button
            ref={newButton}
            variant="ghost"
            size="icon-sm"
            aria-label="New table"
            data-palette-opener="database.new_table"
            onClick={() => setCreating(true)}
          >
            <Plus aria-hidden="true" />
          </Button>
        )}
      </div>
      {schema.isPending ? (
        <Loading thing="tables" className="px-2" />
      ) : schema.isError ? (
        <LoadError
          compact
          error={schema.error}
          retry={() => void schema.refetch()}
        />
      ) : tables.length === 0 ? (
        <EmptyLine className="px-2">No tables yet.</EmptyLine>
      ) : (
        <ul className="flex flex-col gap-0.5">
          {tables.map((table) => {
            const isCurrent =
              current === table.name && !onMigrations && !onSql && !onBackups;
            return (
              <li key={table.name}>
                <Link
                  href={tableHref(databaseNav.rows.route, project, table.name)}
                  aria-current={isCurrent ? "page" : undefined}
                  className={cn(
                    "flex h-8 items-center rounded-md px-2 font-mono text-mono outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
                    isCurrent
                      ? "bg-brand-subtle text-brand-ink"
                      : "text-ink hover:bg-surface",
                  )}
                >
                  <span className="min-w-0 flex-1 truncate">{table.name}</span>
                  {estimates?.has(table.name) && (
                    <span
                      className={cn(
                        "shrink-0 pl-2 font-sans text-caption tabular-nums",
                        isCurrent ? "text-brand-ink" : "text-ink-muted",
                      )}
                    >
                      <Estimate count={estimates.get(table.name) ?? 0} />
                    </span>
                  )}
                </Link>
              </li>
            );
          })}
        </ul>
      )}
      {estimates && tables.length > 0 && (
        <p className="px-2 pt-1 text-caption text-ink-muted">
          Row counts are estimates.
        </p>
      )}
      <div className="mt-3 flex flex-col gap-1 border-t border-border pt-3">
        <Link
          href={migrationsHref(project)}
          aria-current={onMigrations ? "page" : undefined}
          className={cn(
            "flex h-8 items-center gap-2 rounded-md px-2 text-body outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
            onMigrations
              ? "bg-brand-subtle text-brand-ink"
              : "text-ink hover:bg-surface",
          )}
        >
          <History aria-hidden="true" className="size-4" />
          Migrations
        </Link>
        {canChange && (
          <Link
            href={sqlHref(project)}
            aria-current={onSql ? "page" : undefined}
            className={cn(
              "flex h-8 items-center gap-2 rounded-md px-2 text-body outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
              onSql
                ? "bg-brand-subtle text-brand-ink"
                : "text-ink hover:bg-surface",
            )}
          >
            <SquareTerminal aria-hidden="true" className="size-4" />
            SQL console
          </Link>
        )}
        <Link
          href={backupsHref(project)}
          aria-current={onBackups ? "page" : undefined}
          className={cn(
            "flex h-8 items-center gap-2 rounded-md px-2 text-body outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
            onBackups
              ? "bg-brand-subtle text-brand-ink"
              : "text-ink hover:bg-surface",
          )}
        >
          <DatabaseBackup aria-hidden="true" className="size-4" />
          Backups
        </Link>
        {schema.data && (
          <p className="px-2 text-caption text-ink-muted">
            {schema.data.version === 0
              ? "No migrations yet"
              : `Schema version ${schema.data.version}`}
          </p>
        )}
        <p className="px-2 pt-2 text-caption text-ink-muted">
          Schema changes create a migration you can review before it runs.
        </p>
      </div>
      {canChange && (
        <NewTableDialog
          project={project}
          open={creating}
          onOpenChange={setCreating}
          opener={newButton}
        />
      )}
    </nav>
  );
}
