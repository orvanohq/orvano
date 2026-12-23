import { ReadOnlyNote } from "@/components/read-only-note";
import { Database, Plus } from "lucide-react";
import { Link } from "@/router/navigation";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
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
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { databaseNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { useDatabaseName } from "./database-name";
import { Estimate } from "./estimate";
import { NewTableDialog } from "./new-table-dialog";
import { headingId } from "./review/use-migration-flow";
import { tableHref } from "./routes";
import { rulesSummary } from "./rules";
import { useSchema, userColumns } from "./schema";
import { estimatesOf, useTableStats } from "./stats";
import { schemaReadOnlyNote } from "./table-page";

/** One database's landing page (spec 0034, AC-2; spec 0094, AC-26): every table with its counts and who may read it. */
export function DatabaseLanding() {
  const project = useGuardedProjectId();
  const database = useDatabaseName();
  const schema = useSchema(project, database);
  const canChange = hasRole(useRole(), "developer");
  const estimates = estimatesOf(useTableStats(project, database).data);

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-wrap items-end gap-3">
        <div className="flex min-w-0 flex-1 flex-col">
          <h1
            id={headingId}
            tabIndex={-1}
            className="text-h1 font-medium text-ink outline-none"
          >
            Database
          </h1>
          <p className="text-body text-ink-muted">
            The tables of the{" "}
            <span className="font-mono text-mono text-ink">{database}</span>{" "}
            database, their columns, indexes and rules.
          </p>
        </div>
      </header>
      {!canChange && <ReadOnlyNote text={schemaReadOnlyNote} />}
      {schema.isPending ? (
        <TableSkeleton label="Loading the tables" />
      ) : schema.isError ? (
        <LoadError error={schema.error} retry={() => void schema.refetch()} />
      ) : schema.data.tables.length === 0 ? (
        <EmptyState
          icon={Database}
          title="No tables yet"
          action={
            canChange ? (
              <NewTableButton project={project} database={database} />
            ) : undefined
          }
        >
          {canChange
            ? "A table holds your app's rows. Each change you make is shown as a migration you review before it runs."
            : "A table holds the app's rows. The tables of this database show here."}
        </EmptyState>
      ) : (
        <TableScroll label="Tables">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Table</TableHead>
                <TableHead className="text-right">Rows</TableHead>
                <TableHead>Columns</TableHead>
                <TableHead>Indexes</TableHead>
                <TableHead>Rules</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {schema.data.tables.map((table) => (
                <TableRow key={table.name}>
                  <TableCell>
                    <Link
                      href={tableHref(
                        databaseNav.rows.route,
                        project,
                        database,
                        table.name,
                      )}
                      className="rounded-sm font-mono text-mono text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
                    >
                      {table.name}
                    </Link>
                  </TableCell>
                  <TableCell className="text-right text-ink tabular-nums">
                    {estimates?.has(table.name) && (
                      <Estimate count={estimates.get(table.name) ?? 0} />
                    )}
                  </TableCell>
                  <TableCell className="text-ink">
                    {userColumns(table).length}
                  </TableCell>
                  <TableCell className="text-ink">
                    {table.indexes.length}
                  </TableCell>
                  <TableCell className="text-ink">
                    {rulesSummary(table.rules)}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableScroll>
      )}
    </div>
  );
}

function NewTableButton({
  project,
  database,
}: {
  project: string;
  database: string;
}) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  return (
    <>
      <Button ref={button} onClick={() => setOpen(true)}>
        <Plus aria-hidden="true" data-icon="inline-start" />
        New table
      </Button>
      <NewTableDialog
        project={project}
        database={database}
        open={open}
        onOpenChange={setOpen}
        opener={button}
      />
    </>
  );
}
