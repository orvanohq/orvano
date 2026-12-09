"use client";

import { MoreHorizontal, TableProperties } from "lucide-react";
import Link from "next/link";
import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { useEffect, useRef, useState, type ReactNode } from "react";

import type { Schema, TableModel } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/empty-state";
import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { cn } from "@/lib/utils";
import { LoadFailed, MembersLoading } from "@/members/members-table";
import {
  databaseNav,
  databaseTabs,
  normalisePath,
  serviceNav,
} from "@/shell/nav";
import { projectHref } from "@/shell/project-id";
import { useGuardedProjectId } from "@/shell/project-guard";

import { describe, dropTable } from "./operations";
import { RenameTableDialog } from "./rename-table-dialog";
import { headingId, useMigrationFlow } from "./review/use-migration-flow";
import { tableHref } from "./routes";
import { findTable, schemaKey, useSchema } from "./schema";
import { useQueryClient } from "@tanstack/react-query";

/** What a table tab gets: the project, the schema and its table, and whether the person may change it. */
export type TabProps = {
  project: string;
  schema: Schema;
  table: TableModel;
  canChange: boolean;
};

/**
 * One table's page (spec 0034, AC-1 to AC-3): "Database" over the table name in mono, the table actions, the tab strip
 * and the tab. No `table` replaces the address with the landing page (never on the Rows tab, which renders only with a
 * `table`, spec 0037 AC-1); a table the schema lacks shows "Table not found".
 */
export function TablePage({
  actions,
  readOnlyNote,
  children,
}: {
  actions?: (props: TabProps) => ReactNode;
  /** The viewer's note for this tab; the schema tabs keep the default. */
  readOnlyNote?: string;
  children: (props: TabProps) => ReactNode;
}) {
  const project = useGuardedProjectId();
  const name = useSearchParams().get("table");
  const router = useRouter();
  const schema = useSchema(project);
  const canChange = hasRole(useRole(), "developer");

  useEffect(() => {
    if (!name) {
      router.replace(projectHref(serviceNav.database.route, project));
    }
  }, [name, project, router]);

  if (!name) {
    return null;
  }
  if (schema.isPending) {
    return <MembersLoading label="Loading the table" />;
  }
  if (schema.isError) {
    return (
      <LoadFailed error={schema.error} retry={() => void schema.refetch()} />
    );
  }
  const table = findTable(schema.data, name);
  if (!table) {
    return (
      <div className="flex flex-col gap-6">
        <Heading name={name} />
        <EmptyState
          icon={TableProperties}
          title="Table not found"
          action={
            <Button variant="secondary" asChild>
              <Link href={projectHref(serviceNav.database.route, project)}>
                See all tables
              </Link>
            </Button>
          }
        >
          This project has no table named {name}. It may have been renamed or
          dropped.
        </EmptyState>
      </div>
    );
  }

  const props: TabProps = {
    project,
    schema: schema.data,
    table,
    canChange,
  };
  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-wrap items-end gap-3">
        <Heading name={table.name} />
        <div className="flex flex-wrap items-center gap-2">
          {actions?.(props)}
          {canChange && <TableActions project={project} table={table} />}
        </div>
      </header>
      <TableTabs project={project} table={table.name} />
      {!canChange && <ReadOnlyNote text={readOnlyNote} />}
      {children(props)}
    </div>
  );
}

/** "Database" over the name in mono: the page heading, focusable for the focus rules of AC-9. */
function Heading({ name }: { name: string }) {
  return (
    <div className="flex min-w-0 flex-1 flex-col">
      <p className="text-caption font-medium text-ink-muted">Database</p>
      <h1
        id={headingId}
        tabIndex={-1}
        className="truncate font-mono text-h1 font-medium text-ink outline-none"
      >
        {name}
      </h1>
    </div>
  );
}

/** The viewer's note (AC-16; spec 0037 AC-18 gives the Rows tab its own words). */
export function ReadOnlyNote({
  text = "You have read access. Developers and admins change the schema.",
}: {
  text?: string;
}) {
  return (
    <p className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink">
      {text}
    </p>
  );
}

/** The tab strip (AC-1): links with `aria-current`, the current one underlined, never colour alone. */
function TableTabs({ project, table }: { project: string; table: string }) {
  const path = normalisePath(usePathname());
  return (
    <nav aria-label="Table pages" className="border-b border-border">
      <ul className="-mb-px flex gap-4">
        {databaseTabs.map((tab) => {
          const current = tab.route === path;
          return (
            <li key={tab.route}>
              <Link
                href={tableHref(tab.route, project, table)}
                aria-current={current ? "page" : undefined}
                className={cn(
                  "inline-flex h-9 items-center border-b-2 px-1 text-body font-medium outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2",
                  current
                    ? "border-brand text-ink"
                    : "border-transparent text-ink-muted hover:text-ink",
                )}
              >
                {tab.label}
              </Link>
            </li>
          );
        })}
      </ul>
    </nav>
  );
}

/** "Table actions": Rename table (a dialog) and Drop table (planned at once), AC-6. */
function TableActions({
  project,
  table,
}: {
  project: string;
  table: TableModel;
}) {
  const flow = useMigrationFlow();
  const router = useRouter();
  const path = normalisePath(usePathname());
  const client = useQueryClient();
  const trigger = useRef<HTMLButtonElement>(null);
  const [renaming, setRenaming] = useState(false);

  return (
    <>
      <DropdownMenu>
        <DropdownMenuTrigger asChild>
          <Button
            ref={trigger}
            variant="secondary"
            disabled={flow.planning}
            aria-label="Table actions"
          >
            <MoreHorizontal aria-hidden="true" />
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end">
          <DropdownMenuItem onSelect={() => setRenaming(true)}>
            Rename table
          </DropdownMenuItem>
          <DropdownMenuItem
            variant="destructive"
            onSelect={() =>
              flow.planFromMenu(
                {
                  description: describe.dropTable(table.name),
                  operations: [dropTable(table.name)],
                },
                {
                  origin: trigger.current,
                  onApplied: () => {
                    router.replace(
                      projectHref(serviceNav.database.route, project),
                    );
                    return "heading";
                  },
                },
              )
            }
          >
            Drop table
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
      <RenameTableDialog
        project={project}
        table={table.name}
        open={renaming}
        onOpenChange={setRenaming}
        opener={trigger}
        onApplied={async (newName) => {
          await client.refetchQueries({ queryKey: schemaKey(project) });
          const route =
            databaseTabs.find((t) => t.route === path)?.route ??
            databaseNav.schema.route;
          router.replace(tableHref(route, project, newName));
          return "heading";
        }}
      />
    </>
  );
}
