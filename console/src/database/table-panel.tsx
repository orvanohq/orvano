"use client";

import { History, Plus, SquareTerminal } from "lucide-react";
import Link from "next/link";
import { usePathname, useSearchParams } from "next/navigation";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { databaseNav, normalisePath } from "@/shell/nav";

import { Estimate } from "./estimate";
import { NewTableDialog } from "./new-table-dialog";
import { tableHref, migrationsHref, sqlHref } from "./routes";
import { useSchema } from "./schema";
import { estimatesOf, useTableStats } from "./stats";

/**
 * The table panel of every Database page (spec 0034, AC-1; the `TableEditor` mockup's left column): the tables, New
 * table for developers, the Migrations link, the SQL console link for developers (spec 0039, AC-20), the schema
 * version and the note. Below `lg` it stacks above the content.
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
  const tables = schema.data?.tables ?? [];
  const estimates = estimatesOf(useTableStats(project).data);

  return (
    <aside
      aria-label="Tables"
      className="flex flex-col gap-1 border-b border-border bg-surface px-2 py-4 lg:w-56 lg:shrink-0 lg:border-r lg:border-b-0"
    >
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
            onClick={() => setCreating(true)}
          >
            <Plus aria-hidden="true" />
          </Button>
        )}
      </div>
      {schema.isPending ? (
        <p aria-busy="true" className="px-2 text-small text-ink-muted">
          Loading tables…
        </p>
      ) : schema.isError ? (
        <p className="px-2 text-small text-ink-muted">
          The tables could not be loaded.
        </p>
      ) : tables.length === 0 ? (
        <p className="px-2 text-small text-ink-muted">No tables yet.</p>
      ) : (
        <ul className="flex max-h-64 flex-col gap-0.5 overflow-y-auto lg:max-h-[calc(100svh-18rem)]">
          {tables.map((table) => {
            const isCurrent = current === table.name && !onMigrations && !onSql;
            return (
              <li key={table.name}>
                <Link
                  href={tableHref(databaseNav.rows.route, project, table.name)}
                  aria-current={isCurrent ? "page" : undefined}
                  className={cn(
                    "flex h-8 items-center rounded-md px-2 font-mono text-mono outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
                    isCurrent
                      ? "bg-brand-subtle text-brand-ink"
                      : "text-ink hover:bg-surface-subtle",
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
              : "text-ink hover:bg-surface-subtle",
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
                : "text-ink hover:bg-surface-subtle",
            )}
          >
            <SquareTerminal aria-hidden="true" className="size-4" />
            SQL console
          </Link>
        )}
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
    </aside>
  );
}
