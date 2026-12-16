import { CheckCircle2, DatabaseX, Loader2, X } from "lucide-react";
import { Link, useSearchParams } from "@/router/navigation";
import type { ReactNode } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { usePaletteDialog } from "@/palette/intent";
import { useGuardedProjectId } from "@/shell/project-guard";
import { SecondaryPanel } from "@/shell/secondary-panel";

import { DatabaseHeader } from "./database-header";
import { useDatabaseName } from "./database-name";
import { isDatabaseNotFound } from "./databases/databases";
import { EmptyState } from "@/components/states/empty-state";
import { databasesHref, migrationsHref } from "./routes";
import { useSchema } from "./schema";
import {
  headingId,
  MigrationFlowProvider,
  useMigrationFlow,
} from "./review/use-migration-flow";
import { NewTableDialog } from "./new-table-dialog";
import { TablePanel } from "./table-panel";

/**
 * The Database area's frame (spec 0034, AC-1): the area header with the database switcher (spec 0094, AC-26), the
 * Tables panel (in the shell's panel column, or the picker below 1024px, spec 0074), the change flow every page shares,
 * and above the page the notice of the last apply and the alert of a change planned from a menu. Every page below acts
 * in the database `?database=` names (absent means `default`); one the project no longer has shows "Database not found"
 * instead of the pages.
 */
export function DatabaseFrame({ children }: { children: ReactNode }) {
  const project = useGuardedProjectId();
  const database = useDatabaseName();
  const table = useSearchParams().get("table");
  const schema = useSchema(project, database);
  const missing = isDatabaseNotFound(schema.error);
  return (
    <MigrationFlowProvider project={project} database={database}>
      <div className="flex min-w-0 flex-col gap-4">
        <SecondaryPanel noun="Table" plural="Tables" current={table}>
          <TablePanel project={project} database={database} />
        </SecondaryPanel>
        <DatabaseHeader project={project} database={database} />
        {missing ? (
          <DatabaseNotFound project={project} database={database} />
        ) : (
          <>
            <FlowMessages project={project} database={database} />
            {children}
            <PaletteNewTable project={project} database={database} />
          </>
        )}
      </div>
    </MigrationFlowProvider>
  );
}

/** A `?database=` the project does not have (spec 0094, AC-26): the empty state, with the way back to the list. */
function DatabaseNotFound({
  project,
  database,
}: {
  project: string;
  database: string;
}) {
  return (
    <div className="flex flex-col gap-6">
      <div className="flex min-w-0 flex-col">
        <p className="text-caption font-medium text-ink-muted">Database</p>
        <h1
          id={headingId}
          tabIndex={-1}
          className="truncate font-mono text-h1 font-medium text-ink outline-none"
        >
          {database}
        </h1>
      </div>
      <EmptyState
        icon={DatabaseX}
        title="Database not found"
        action={
          <Button variant="secondary" asChild>
            <Link href={databasesHref(project)}>See all databases</Link>
          </Button>
        }
      >
        This project has no database named {database}. It may have been deleted.
      </EmptyState>
    </div>
  );
}

/**
 * The command palette's New table (spec 0088): its own copy of the dialog, since the panel's is not mounted while its
 * sheet is closed below 1024px. Focus goes back to the panel's New table button when it is on screen.
 */
function PaletteNewTable({
  project,
  database,
}: {
  project: string;
  database: string;
}) {
  const canChange = hasRole(useRole(), "developer");
  const dialog = usePaletteDialog("database.new_table", canChange);
  return canChange ? (
    <NewTableDialog
      project={project}
      database={database}
      open={dialog.open}
      onOpenChange={dialog.setOpen}
      opener={dialog.opener}
    />
  ) : null;
}

function FlowMessages({
  project,
  database,
}: {
  project: string;
  database: string;
}) {
  const flow = useMigrationFlow();
  return (
    <>
      <div role="status" aria-live="polite" className="empty:hidden">
        {flow.planning ? (
          <p className="flex items-center gap-2 text-small text-ink-muted">
            <Loader2 aria-hidden="true" className="size-4 animate-spin" />
            Planning the change…
          </p>
        ) : flow.notice ? (
          <p className="flex items-center gap-2 rounded-md border border-success bg-success-subtle px-3 py-2 text-small text-ink">
            <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
            {flow.notice}
          </p>
        ) : null}
      </div>
      <div role="alert" aria-live="assertive" className="empty:hidden">
        {flow.alert && (
          <div className="flex items-start gap-3 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
            <div className="flex min-w-0 flex-1 flex-col gap-1">
              <p className="font-semibold">{flow.alert.title}</p>
              <p>{flow.alert.body}</p>
              {flow.alert.entries.length > 0 && (
                <ul className="ml-4 list-disc">
                  {flow.alert.entries.map((e, i) => (
                    <li key={i}>{e.detail}</li>
                  ))}
                </ul>
              )}
              {flow.alert.limitReached && (
                <Link
                  href={migrationsHref(project, database, {
                    status: "planned",
                  })}
                  className="text-brand-ink underline underline-offset-4"
                >
                  See the planned migrations
                </Link>
              )}
            </div>
            <Button
              variant="ghost"
              size="icon-sm"
              aria-label="Dismiss"
              onClick={flow.dismissAlert}
            >
              <X aria-hidden="true" />
            </Button>
          </div>
        )}
      </div>
    </>
  );
}
