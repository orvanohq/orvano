import { useQueryClient } from "@tanstack/react-query";
import { Copy, Loader2, SearchX } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useEffect, useMemo, useRef, useState } from "react";

import type {
  ColumnModel,
  DbRow,
  ProjectId,
  Schema,
  TableModel,
} from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetFooter,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { management } from "@/lib/api/transport";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { ConfirmDialog } from "@/members/confirm-dialog";

import { useDatabaseName } from "../database-name";
import { schemaKey, userColumns } from "../schema";

import { CellValue, TimeValue } from "./cells";
import { deleteReason } from "./delete-rows";
import { fieldId, RowFields } from "./row-fields";
import { sheetProblem, type SheetProblem } from "./row-errors";
import {
  fileDeleteNote,
  gridColumns,
  relationDisplay,
  rowsKey,
  useRow,
  uuidPattern,
  type GridSelect,
} from "./rows";
import { fieldText, readField } from "./values";

/** What the sheet shows: nothing, one row by ID (`?row=`), or the empty insert form. */
export type SheetMode =
  | { kind: "closed" }
  | { kind: "row"; id: string }
  | { kind: "insert"; key: number };

/** What a finished change tells the page. */
export type RowChange = "inserted" | "saved" | "deleted";

const prefix = "row-field";

/** The columns the forms edit: the user columns in schema order, then `owner_id` (AC-11). */
function formColumns(table: TableModel): ColumnModel[] {
  return [
    ...userColumns(table),
    ...table.columns.filter((c) => c.system && c.name === "owner_id"),
  ];
}

/** Focuses the first field of the sheet's form once it is on screen (AC-10). */
function useFocusFirst(column: string | undefined) {
  useEffect(() => {
    if (!column) {
      return;
    }
    const frame = requestAnimationFrame(() =>
      document.getElementById(fieldId(prefix, column))?.focus(),
    );
    return () => cancelAnimationFrame(frame);
  }, [column]);
}

/**
 * The row sheet (spec 0037, AC-10 to AC-16): a side sheet that reads one row with the grid's `select`, shows it read
 * only to viewers and as a form to developers, inserts a new row, saves only changed fields and deletes the row.
 */
export function RowSheet({
  project,
  schema,
  table,
  grid,
  mode,
  canChange,
  onClose,
  onChanged,
  onCloseAutoFocus,
}: {
  project: string;
  schema: Schema;
  table: TableModel;
  grid: GridSelect;
  mode: SheetMode;
  canChange: boolean;
  onClose: () => void;
  onChanged: (change: RowChange, id: string) => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const content = useRef<HTMLDivElement>(null);
  const insert = mode.kind === "insert";
  return (
    <Sheet
      open={mode.kind !== "closed"}
      onOpenChange={(next) => !next && onClose()}
    >
      <SheetContent
        ref={content}
        side="right"
        className="w-full gap-0 sm:max-w-xl"
        onOpenAutoFocus={(event) => {
          // The form focuses its first field once it is on screen; a viewer starts on Close.
          event.preventDefault();
          const close = content.current?.querySelector<HTMLElement>(
            "[data-slot=sheet-close]",
          );
          if (!canChange && close) {
            close.focus();
          } else {
            content.current?.focus();
          }
        }}
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle>{insert ? "Insert row" : "Row"}</SheetTitle>
          {mode.kind === "row" && (
            <p className="font-mono text-mono-small break-all text-ink">
              {mode.id}
            </p>
          )}
          <SheetDescription>
            {insert ? `A new row of ${table.name}.` : `A row of ${table.name}.`}
          </SheetDescription>
        </SheetHeader>
        {mode.kind === "insert" && (
          <RowForm
            key={`insert-${mode.key}`}
            project={project}
            schema={schema}
            table={table}
            grid={grid}
            row={null}
            onChanged={onChanged}
          />
        )}
        {mode.kind === "row" && (
          <LoadedRow
            project={project}
            schema={schema}
            table={table}
            grid={grid}
            id={mode.id}
            canChange={canChange}
            onChanged={onChanged}
          />
        )}
      </SheetContent>
    </Sheet>
  );
}

function LoadedRow({
  project,
  schema,
  table,
  grid,
  id,
  canChange,
  onChanged,
}: {
  project: string;
  schema: Schema;
  table: TableModel;
  grid: GridSelect;
  id: string;
  canChange: boolean;
  onChanged: (change: RowChange, id: string) => void;
}) {
  const database = useDatabaseName();
  const row = useRow(project, database, table.name, id, grid.select);
  const missing =
    !uuidPattern.test(id) ||
    (row.error instanceof OrvanoApiError &&
      row.error.code === "db.row_not_found");

  if (missing) {
    return (
      <div className="flex flex-col items-center gap-2 p-6 text-center">
        <SearchX aria-hidden="true" className="size-6 text-ink-muted" />
        <p className="text-body font-semibold text-ink">Row not found</p>
        <p className="text-small text-ink-muted">
          {table.name} has no row with the ID{" "}
          <span className="font-mono break-all">{id}</span>.
        </p>
      </div>
    );
  }
  if (row.isError) {
    return (
      <div className="p-4">
        <LoadError error={row.error} retry={() => void row.refetch()} />
      </div>
    );
  }
  if (!row.data) {
    return (
      <div className="p-4">
        <TableSkeleton label="Loading the row" />
      </div>
    );
  }
  return canChange ? (
    <RowForm
      key={id}
      project={project}
      schema={schema}
      table={table}
      grid={grid}
      row={row.data}
      onChanged={onChanged}
    />
  ) : (
    <div className="flex-1 overflow-y-auto p-4">
      <SystemFields row={row.data} />
      <ReadList table={table} grid={grid} row={row.data} />
    </div>
  );
}

/** The read only system fields at the top (AC-10): `id` with a copy button, `created_at`, `updated_at`. */
function SystemFields({ row }: { row: DbRow }) {
  const [copied, setCopied] = useState(false);
  const id = String(row.id);
  return (
    <dl className="mb-4 grid grid-cols-[auto_1fr] items-center gap-x-4 gap-y-2 rounded-md border border-border bg-surface-subtle p-3 text-small">
      <dt className="font-mono text-mono-small text-ink-muted">id</dt>
      <dd className="flex min-w-0 items-center gap-1">
        <span className="truncate font-mono text-mono-small text-ink">
          {id}
        </span>
        <Button
          type="button"
          variant="ghost"
          size="icon-sm"
          aria-label="Copy row ID"
          onClick={() => {
            void navigator.clipboard?.writeText(id).then(() => setCopied(true));
          }}
        >
          <Copy aria-hidden="true" />
        </Button>
        <span role="status" className="sr-only">
          {copied ? "Row ID copied." : ""}
        </span>
      </dd>
      {(["created_at", "updated_at"] as const).map((name) => (
        <div key={name} className="contents">
          <dt className="font-mono text-mono-small text-ink-muted">{name}</dt>
          <dd className="text-ink">
            {typeof row[name] === "string" ? (
              <TimeValue iso={row[name] as string} />
            ) : null}
          </dd>
        </div>
      ))}
    </dl>
  );
}

/** A viewer's sheet (AC-10): every other column as a name and its value, rendered as the grid does. */
function ReadList({
  table,
  grid,
  row,
}: {
  table: TableModel;
  grid: GridSelect;
  row: DbRow;
}) {
  const columns = gridColumns(table).filter(
    (c) => !["id", "created_at", "updated_at"].includes(c.name) || !c.system,
  );
  return (
    <dl className="flex flex-col gap-3">
      {columns.map((column) => (
        <div key={column.name} className="flex flex-col gap-1">
          <dt className="font-mono text-mono-small text-ink-muted">
            {column.name}
          </dt>
          <dd className="min-w-0 text-body">
            <CellValue
              column={column}
              row={row}
              expansion={grid.expansions.get(column.name)}
              wrap
            />
          </dd>
        </div>
      ))}
    </dl>
  );
}

/**
 * The insert form (`row` null, AC-11) or the edit form (AC-12). The fields start from the row as it was loaded; a
 * refetch while the sheet is open does not change them. Errors stay in the sheet with the person's input (AC-15).
 */
function RowForm({
  project,
  schema,
  table,
  grid,
  row,
  onChanged,
}: {
  project: string;
  schema: Schema;
  table: TableModel;
  grid: GridSelect;
  row: DbRow | null;
  onChanged: (change: RowChange, id: string) => void;
}) {
  const client = useQueryClient();
  const database = useDatabaseName();
  const columns = useMemo(() => formColumns(table), [table]);
  const initial = useMemo(() => {
    const texts: Record<string, string> = {};
    const labels: Record<string, string> = {};
    for (const column of columns) {
      texts[column.name] = row ? fieldText(column, row[column.name]) : "";
      if (row && column.type === "relation") {
        const shown = relationDisplay(row, grid.expansions.get(column.name));
        if (shown !== null) {
          labels[column.name] = shown;
        }
      }
    }
    return { texts, labels };
    // The form works on the row as it was first loaded (AC-12).
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  const [texts, setTexts] = useState(initial.texts);
  const [labels, setLabels] = useState(initial.labels);
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [problem, setProblem] = useState<SheetProblem["alert"]>(null);
  const [gone, setGone] = useState(false);
  const [busy, setBusy] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const alertRef = useRef<HTMLDivElement>(null);
  const deleteButton = useRef<HTMLButtonElement>(null);
  useFocusFirst(columns[0]?.name);

  const id = row ? String(row.id) : null;
  const changed = columns.filter(
    (c) => texts[c.name] !== initial.texts[c.name],
  );
  const options = { project: project as ProjectId };

  const fail = (error: unknown) => {
    const mapped = sheetProblem(error, columns);
    setErrors(mapped.fields);
    setProblem(mapped.alert);
    if (mapped.schemaChanged) {
      void client.invalidateQueries({
        queryKey: schemaKey(project, database),
      });
    }
    if (mapped.gone) {
      setGone(true);
      void client.invalidateQueries({
        queryKey: rowsKey(project, database, table.name),
      });
    }
    requestAnimationFrame(() => {
      const first = Object.keys(mapped.fields)[0];
      (first
        ? document.getElementById(fieldId(prefix, first))
        : alertRef.current
      )?.focus();
    });
  };

  /** Reads every field to send: on insert the filled ones, on edit the changed ones (a cleared one as `null`). */
  const collect = (): DbRow | null => {
    const found: Record<string, string> = {};
    const body: DbRow = {};
    for (const column of row ? changed : columns) {
      const result = readField(column, texts[column.name] ?? "");
      const required =
        column.required &&
        (row !== null ||
          column.default === null ||
          column.default === undefined);
      if (result.kind === "error") {
        found[column.name] = result.message;
      } else if (result.kind === "none") {
        if (required) {
          found[column.name] = "Required";
        } else if (row) {
          body[column.name] = null;
        }
      } else {
        body[column.name] = result.value;
      }
    }
    setErrors(found);
    setProblem(null);
    const first = Object.keys(found)[0];
    if (first) {
      document.getElementById(fieldId(prefix, first))?.focus();
      return null;
    }
    return body;
  };

  const submit = async () => {
    const body = collect();
    if (!body) {
      return;
    }
    setBusy(true);
    try {
      if (row && id) {
        await management.tableRow.update(
          database,
          table.name,
          id,
          body,
          { select: grid.select },
          options,
        );
        onChanged("saved", id);
      } else {
        const created = await management.tableRow.create(
          database,
          table.name,
          body,
          { select: grid.select },
          options,
        );
        onChanged("inserted", String(created.id));
      }
    } catch (error) {
      fail(error);
    } finally {
      setBusy(false);
    }
  };

  const remove = async () => {
    if (!id) {
      return;
    }
    try {
      await management.tableRow.delete(database, table.name, id, options);
      onChanged("deleted", id);
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "db.row_not_found"
      ) {
        onChanged("deleted", id);
        return;
      }
      setProblem({
        title: "The row was not deleted.",
        body: deleteReason(error),
        entries: [],
      });
      requestAnimationFrame(() => alertRef.current?.focus());
    }
  };

  return (
    <form
      noValidate
      className="flex min-h-0 flex-1 flex-col"
      onSubmit={(event) => {
        event.preventDefault();
        if (!busy && !gone) {
          void submit();
        }
      }}
    >
      <div className="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto p-4">
        <div
          ref={alertRef}
          tabIndex={-1}
          role="alert"
          className="outline-none empty:hidden"
        >
          {problem && (
            <div className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
              <p className="font-semibold">{problem.title}</p>
              {problem.body && <p>{problem.body}</p>}
              {problem.entries.length > 0 && (
                <ul className="ml-4 list-disc">
                  {problem.entries.map((entry, i) => (
                    <li key={i}>{entry}</li>
                  ))}
                </ul>
              )}
            </div>
          )}
        </div>
        {row && <SystemFields row={row} />}
        <RowFields
          idPrefix={prefix}
          project={project}
          schema={schema}
          columns={columns}
          mode={row ? "edit" : "insert"}
          texts={texts}
          labels={labels}
          errors={errors}
          disabled={busy || gone}
          onText={(column, text) => setTexts((t) => ({ ...t, [column]: text }))}
          onLabel={(column, label) =>
            setLabels((l) => ({ ...l, [column]: label }))
          }
        />
      </div>
      <SheetFooter className="flex-row flex-wrap items-center justify-end gap-2 border-t border-border">
        {row && !gone && (
          <Button
            ref={deleteButton}
            type="button"
            variant="destructive"
            className="mr-auto"
            disabled={busy}
            onClick={() => setConfirming(true)}
          >
            Delete row
          </Button>
        )}
        {!gone && (
          <Button
            type="submit"
            disabled={busy || (row !== null && changed.length === 0)}
          >
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            {row ? "Save" : "Insert"}
          </Button>
        )}
      </SheetFooter>
      {row && (
        <ConfirmDialog
          open={confirming}
          onOpenChange={setConfirming}
          title="Delete this row?"
          description={[fileDeleteNote(table), "This cannot be undone."]
            .filter(Boolean)
            .join(" ")}
          action="Delete row"
          destructive
          onConfirm={remove}
          onCloseAutoFocus={(event) => {
            if (deleteButton.current?.isConnected) {
              event.preventDefault();
              deleteButton.current.focus();
            }
          }}
        />
      )}
    </form>
  );
}
