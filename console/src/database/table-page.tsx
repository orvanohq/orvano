import { ReadOnlyNote } from "@/components/read-only-note";
import { MoreHorizontal, TableProperties } from "lucide-react";
import {
  Link,
  usePathname,
  useRouter,
  useSearchParams,
} from "@/router/navigation";
import { useEffect, useRef, useState, type ReactNode } from "react";

import type { Schema, TableModel } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { databaseNav, databaseTabs, normalisePath } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { describe, dropTable } from "./operations";
import { RenameTableDialog } from "./rename-table-dialog";
import { headingId, useMigrationFlow } from "./review/use-migration-flow";
import { useDatabaseName } from "./database-name";
import { databaseHref, tableHref } from "./routes";
import { findTable, schemaKey, useSchema } from "./schema";
import { useQueryClient } from "@tanstack/react-query";
import { SectionNav } from "@/components/section-nav";
import { usePaletteAction } from "@/palette/intent";

/** What a table tab gets: the project, the open database, its schema and the table, and whether the person may change it. */
export type TabProps = {
  project: string;
  /** The open database (spec 0094, AC-26). */
  database: string;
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
  readOnlyNote = schemaReadOnlyNote,
  children,
}: {
  actions?: (props: TabProps) => ReactNode;
  /** The viewer's note for this tab; the schema tabs keep the default. */
  readOnlyNote?: string;
  children: (props: TabProps) => ReactNode;
}) {
  const project = useGuardedProjectId();
  const database = useDatabaseName();
  const name = useSearchParams().get("table");
  const router = useRouter();
  const schema = useSchema(project, database);
  const canChange = hasRole(useRole(), "developer");

  useEffect(() => {
    if (!name) {
      router.replace(databaseHref(project, database));
    }
  }, [name, project, database, router]);

  if (!name) {
    return null;
  }
  if (schema.isPending || schema.isError) {
    return (
      <div className="flex flex-col gap-4">
        <Heading name={name} />
        {schema.isPending ? (
          <TableSkeleton label="Loading the table" />
        ) : (
          <LoadError error={schema.error} retry={() => void schema.refetch()} />
        )}
      </div>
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
              <Link href={databaseHref(project, database)}>See all tables</Link>
            </Button>
          }
        >
          The {database} database has no table named {name}. It may have been
          renamed or dropped.
        </EmptyState>
      </div>
    );
  }

  const props: TabProps = {
    project,
    database,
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
          {canChange && (
            <TableActions project={project} database={database} table={table} />
          )}
        </div>
      </header>
      <TableTabs project={project} database={database} table={table.name} />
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

/** The viewer's note on the pages about the schema (AC-16; spec 0037 AC-18 gives the Rows tab its own words). */
export const schemaReadOnlyNote =
  "You have read access. Developers and admins change the schema.";

/** The table's tab strip (AC-1; spec 0074, AC-25): `SectionNav` over `databaseTabs`. */
function TableTabs({
  project,
  database,
  table,
}: {
  project: string;
  database: string;
  table: string;
}) {
  const path = normalisePath(usePathname());
  return (
    <SectionNav
      label="Table pages"
      items={databaseTabs.map((tab) => ({
        href: tableHref(tab.route, project, database, table),
        label: tab.label,
        current: tab.route === path ? "page" : false,
      }))}
    />
  );
}

/** "Table actions": Rename table (a dialog) and Drop table (planned at once), AC-6. */
function TableActions({
  project,
  database,
  table,
}: {
  project: string;
  database: string;
  table: TableModel;
}) {
  const flow = useMigrationFlow();
  const router = useRouter();
  const path = normalisePath(usePathname());
  const client = useQueryClient();
  const trigger = useRef<HTMLButtonElement>(null);
  const [renaming, setRenaming] = useState(false);

  // Drop table plans at once and opens the review, as the menu item does (spec 0034, AC-6).
  const drop = () =>
    flow.planFromMenu(
      {
        description: describe.dropTable(table.name),
        operations: [dropTable(table.name)],
      },
      {
        origin: trigger.current,
        onApplied: () => {
          router.replace(databaseHref(project, database));
          return "heading";
        },
      },
    );
  const rename = () => setRenaming(true);
  // The command palette's Rename table and Drop table run the same two functions (spec 0088).
  usePaletteAction("database.rename_table", rename, {
    enabled: true,
    target: table.name,
  });
  usePaletteAction("database.drop_table", drop, {
    enabled: true,
    target: table.name,
    ready: !flow.planning,
  });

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
          <DropdownMenuItem onSelect={rename}>Rename table</DropdownMenuItem>
          <DropdownMenuItem variant="destructive" onSelect={drop}>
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
          await client.refetchQueries({
            queryKey: schemaKey(project, database),
          });
          const route =
            databaseTabs.find((t) => t.route === path)?.route ??
            databaseNav.schema.route;
          router.replace(tableHref(route, project, database, newName));
          return "heading";
        }}
      />
    </>
  );
}
