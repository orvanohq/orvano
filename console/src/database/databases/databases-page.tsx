import { ReadOnlyNote } from "@/components/read-only-note";
import { DatabaseBackup, Plus } from "lucide-react";
import { useRef, useState } from "react";

import type { DatabaseInfo } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { PageHeader } from "@/components/page-header";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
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
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";
import { Link } from "@/router/navigation";
import { useGuardedProjectId } from "@/shell/project-guard";

import { defaultDatabase } from "../database-name";
import { backupsHref, databaseHref } from "../routes";

import { typeLabel, useDatabases } from "./databases";
import { DeleteDatabaseDialog } from "./delete-database-dialog";
import { NewDatabaseDialog } from "./new-database-dialog";

/** The id of the page heading, where focus lands after a delete (the row that opened it is gone). */
const headingId = "databases-heading";

/**
 * The Databases page (spec 0094, AC-26), where the Database area opens: every database of the project with its type,
 * table count and creation time, Create database and Delete for developers and up (never on `default`), and the
 * project's Backups, which hold every database. Choosing a database opens its tables.
 */
export function DatabasesPage() {
  const project = useGuardedProjectId();
  const databases = useDatabases(project);
  const canChange = hasRole(useRole(), "developer");
  const [creating, setCreating] = useState(false);
  const [deleting, setDeleting] = useState<DatabaseInfo | null>(null);
  const createButton = useRef<HTMLButtonElement>(null);
  const deleteButtons = useRef(new Map<string, HTMLButtonElement>());
  const deleted = useRef(false);
  // The row whose Delete opened the dialog; `deleting` is already null when the dialog hands focus back.
  const openedFrom = useRef<string | null>(null);
  const [announcement, setAnnouncement] = useState("");

  const openCreate = () => setCreating(true);
  // The command palette's Create database opens this same dialog (spec 0094, AC-26).
  usePaletteAction("database.create", openCreate, { enabled: canChange });

  return (
    <div className="flex flex-col gap-6">
      <PageHeader
        title="Databases"
        titleId={headingId}
        description="Each database has its own tables, rules, migrations and SQL console. Backups hold every database of the project."
        actions={
          <>
            <Button variant="secondary" asChild>
              <Link href={backupsHref(project)}>
                <DatabaseBackup aria-hidden="true" data-icon="inline-start" />
                Backups
              </Link>
            </Button>
            {canChange && (
              <Button
                ref={createButton}
                data-palette-opener="database.create"
                onClick={openCreate}
              >
                <Plus aria-hidden="true" data-icon="inline-start" />
                Create database
              </Button>
            )}
          </>
        }
      />
      {!canChange && (
        <ReadOnlyNote text="You have read access. Developers and admins create and delete databases." />
      )}
      <p role="status" aria-live="polite" className="sr-only">
        {announcement}
      </p>
      {databases.isPending ? (
        <TableSkeleton label="Loading the databases" />
      ) : databases.isError ? (
        <LoadError
          error={databases.error}
          retry={() => void databases.refetch()}
        />
      ) : (
        <TableScroll label="Databases">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Name</TableHead>
                <TableHead>Type</TableHead>
                <TableHead className="text-right">Tables</TableHead>
                <TableHead>Created</TableHead>
                {canChange && (
                  <TableHead>
                    <span className="sr-only">Actions</span>
                  </TableHead>
                )}
              </TableRow>
            </TableHeader>
            <TableBody>
              {databases.data.map((database) => (
                <TableRow key={database.id}>
                  <TableCell>
                    <span className="flex items-center gap-2">
                      <Link
                        href={databaseHref(project, database.name)}
                        className="rounded-sm font-mono text-mono text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
                      >
                        {database.name}
                      </Link>
                      {database.name === defaultDatabase && (
                        <Badge>Default</Badge>
                      )}
                    </span>
                  </TableCell>
                  <TableCell className="text-ink">
                    {typeLabel(database.type)}
                  </TableCell>
                  <TableCell className="text-right text-ink tabular-nums">
                    {database.table_count}
                  </TableCell>
                  <TableCell className="text-ink">
                    <When value={database.created_at} />
                  </TableCell>
                  {canChange && (
                    <TableCell className="text-right">
                      {database.name !== defaultDatabase && (
                        <Button
                          ref={(button) => {
                            if (button) {
                              deleteButtons.current.set(database.name, button);
                            } else {
                              deleteButtons.current.delete(database.name);
                            }
                          }}
                          variant="ghost"
                          size="sm"
                          className="text-destructive"
                          aria-label={`Delete database ${database.name}`}
                          onClick={() => {
                            openedFrom.current = database.name;
                            setDeleting(database);
                          }}
                        >
                          Delete
                        </Button>
                      )}
                    </TableCell>
                  )}
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableScroll>
      )}
      {canChange && (
        <>
          <NewDatabaseDialog
            project={project}
            open={creating}
            onOpenChange={setCreating}
            opener={createButton}
          />
          <DeleteDatabaseDialog
            project={project}
            database={deleting}
            onOpenChange={(open) => {
              if (!open) {
                setDeleting(null);
              }
            }}
            onDeleted={(name) => {
              deleted.current = true;
              setDeleting(null);
              setAnnouncement(`Database ${name} deleted.`);
            }}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              const name = openedFrom.current;
              openedFrom.current = null;
              const opener = name ? deleteButtons.current.get(name) : null;
              if (!deleted.current && opener?.isConnected) {
                opener.focus();
              } else {
                document.getElementById(headingId)?.focus();
              }
              deleted.current = false;
            }}
          />
        </>
      )}
    </div>
  );
}
