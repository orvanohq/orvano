import { Lock, MoreHorizontal, Plus } from "lucide-react";
import { useRef, useState } from "react";

import type { ColumnModel, TableModel } from "@orvano/management";

import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { usePaletteAction } from "@/palette/intent";

import { ColumnDialog } from "./column-dialog";
import { defaultWords, describe, dropColumn } from "./operations";
import { useMigrationFlow } from "./review/use-migration-flow";
import { isUniqueColumn } from "./schema";
import type { TabProps } from "./table-page";

/** "Add column", beside the table actions (AC-3; the mockup's header button). */
export function AddColumnButton({ table, schema }: TabProps) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  // Shown to developers only, so the palette's intent finds the gate already passed (spec 0088).
  usePaletteAction("database.add_column", () => setOpen(true), {
    enabled: true,
    target: table.name,
  });
  return (
    <>
      <Button ref={button} variant="secondary" onClick={() => setOpen(true)}>
        <Plus aria-hidden="true" data-icon="inline-start" />
        Add column
      </Button>
      <ColumnDialog
        table={table}
        tables={schema.tables.map((t) => t.name)}
        open={open}
        onOpenChange={setOpen}
        opener={button}
      />
    </>
  );
}

/**
 * The Schema tab (spec 0034, AC-3): every column with its type, required, default and unique; the system columns first
 * with a badge and no actions; Edit and Drop on the others for developers.
 */
export function SchemaTab({ table, schema, canChange }: TabProps) {
  const [editing, setEditing] = useState<ColumnModel | null>(null);
  const opener = useRef<HTMLElement | null>(null);
  const tables = schema.tables.map((t) => t.name);

  return (
    <>
      <TableScroll label={`Columns of ${table.name}`}>
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Column</TableHead>
              <TableHead>Type</TableHead>
              <TableHead>Required</TableHead>
              <TableHead>Default</TableHead>
              <TableHead>Unique</TableHead>
              {canChange && (
                <TableHead>
                  <span className="sr-only">Actions</span>
                </TableHead>
              )}
            </TableRow>
          </TableHeader>
          <TableBody>
            {table.columns.map((column) => (
              <TableRow key={column.name}>
                <TableCell>
                  <span className="flex items-center gap-2">
                    <span className="font-mono text-mono text-ink">
                      {column.name}
                    </span>
                    {column.system && (
                      <Badge>
                        <Lock aria-hidden="true" className="size-3" />
                        System
                      </Badge>
                    )}
                  </span>
                </TableCell>
                <TableCell>
                  <TypeCell column={column} />
                </TableCell>
                <TableCell className="text-ink">
                  {column.required ? "Required" : "Optional"}
                </TableCell>
                <TableCell>
                  <span className="line-clamp-3 font-mono text-mono-small break-all whitespace-pre-wrap text-ink">
                    {defaultWords(column.default, column.type)}
                  </span>
                </TableCell>
                <TableCell className="text-ink">
                  {isUniqueColumn(table, column.name) ? "Unique" : ""}
                </TableCell>
                {canChange && (
                  <TableCell className="w-12 text-right">
                    {!column.system && (
                      <ColumnActions
                        table={table}
                        column={column}
                        onEdit={(trigger) => {
                          opener.current = trigger;
                          setEditing(column);
                        }}
                      />
                    )}
                  </TableCell>
                )}
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableScroll>
      {canChange && (
        <ColumnDialog
          table={table}
          tables={tables}
          column={editing ?? undefined}
          open={editing !== null}
          onOpenChange={(next) => !next && setEditing(null)}
          opener={opener}
        />
      )}
    </>
  );
}

/** A column's type as `schema.get` gives it, with its enum values, its relation target or its bucket (AC-3; spec 0051). */
function TypeCell({ column }: { column: ColumnModel }) {
  if (column.type === "relation") {
    return (
      <span className="flex flex-col">
        <span className="font-mono text-mono-small text-ink">
          relation → {column.references}
        </span>
        <span className="text-caption text-ink-muted">
          on delete {(column.on_delete ?? "restrict").replace("_", " ")}
        </span>
      </span>
    );
  }
  if (column.type === "file") {
    return (
      <span className="flex flex-col">
        <span className="font-mono text-mono-small text-ink">
          file in {column.bucket ?? "no bucket"}
        </span>
        <span className="text-caption text-ink-muted">
          {column.on_row_delete === "delete"
            ? "row delete deletes the file"
            : "row delete keeps the file"}
        </span>
      </span>
    );
  }
  if (column.type === "enum") {
    return (
      <span className="flex flex-col">
        <span className="font-mono text-mono-small text-ink">enum</span>
        <span className="text-caption text-ink-muted">
          {(column.values ?? []).join(", ")}
        </span>
      </span>
    );
  }
  return (
    <span className="font-mono text-mono-small text-ink">{column.type}</span>
  );
}

/** "Actions for column <name>": Edit (a dialog) and Drop (planned at once, AC-5). */
function ColumnActions({
  table,
  column,
  onEdit,
}: {
  table: TableModel;
  column: ColumnModel;
  onEdit: (trigger: HTMLElement | null) => void;
}) {
  const flow = useMigrationFlow();
  const trigger = useRef<HTMLButtonElement>(null);
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button
          ref={trigger}
          variant="ghost"
          size="icon-sm"
          disabled={flow.planning}
          aria-label={`Actions for column ${column.name}`}
        >
          <MoreHorizontal aria-hidden="true" />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end">
        <DropdownMenuItem onSelect={() => onEdit(trigger.current)}>
          Edit
        </DropdownMenuItem>
        <DropdownMenuItem
          variant="destructive"
          onSelect={() =>
            flow.planFromMenu(
              {
                description: describe.dropColumn(table.name, column.name),
                operations: [dropColumn(table.name, column.name)],
              },
              { origin: trigger.current },
            )
          }
        >
          Drop
        </DropdownMenuItem>
      </DropdownMenuContent>
    </DropdownMenu>
  );
}
