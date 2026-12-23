import { ListTree, Lock, Plus } from "lucide-react";
import { useRef, useState } from "react";

import type { IndexModel, TableModel } from "@orvano/management";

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
import { usePaletteAction } from "@/palette/intent";

import { IndexDialog } from "./index-dialog";
import { describe, dropIndex } from "./operations";
import { useMigrationFlow } from "./review/use-migration-flow";
import type { TabProps } from "./table-page";

/** "Add index", beside the table actions (AC-7). */
export function AddIndexButton({ table }: TabProps) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  // Shown to developers only, so the palette's intent finds the gate already passed (spec 0088).
  usePaletteAction("database.add_index", () => setOpen(true), {
    enabled: true,
    target: table.name,
  });
  return (
    <>
      <Button ref={button} variant="secondary" onClick={() => setOpen(true)}>
        <Plus aria-hidden="true" data-icon="inline-start" />
        Add index
      </Button>
      <IndexDialog
        table={table}
        open={open}
        onOpenChange={setOpen}
        opener={button}
      />
    </>
  );
}

/** The Indexes tab (spec 0034, AC-7): each index's name, columns in order and whether it is unique. */
export function IndexesTab({ table, canChange }: TabProps) {
  if (table.indexes.length === 0) {
    return (
      <EmptyState icon={ListTree} title="No indexes yet">
        {canChange
          ? "Add an index to make lookups by a column fast, or to keep its values unique."
          : "An index makes lookups by a column fast, or keeps its values unique. This table's indexes show here."}
      </EmptyState>
    );
  }
  return (
    <TableScroll label={`Indexes of ${table.name}`}>
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead>Index</TableHead>
            <TableHead>Columns</TableHead>
            <TableHead>Unique</TableHead>
            {canChange && (
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            )}
          </TableRow>
        </TableHeader>
        <TableBody>
          {table.indexes.map((index) => (
            <TableRow key={index.name}>
              <TableCell>
                <span className="flex items-center gap-2">
                  <span className="font-mono text-mono text-ink">
                    {index.name}
                  </span>
                  {index.system && (
                    <Badge>
                      <Lock aria-hidden="true" className="size-3" />
                      System
                    </Badge>
                  )}
                </span>
              </TableCell>
              <TableCell className="font-mono text-mono-small text-ink">
                {index.columns.join(", ")}
              </TableCell>
              <TableCell className="text-ink">
                {index.unique ? "Unique" : "Not unique"}
              </TableCell>
              {canChange && (
                <TableCell className="w-24 text-right">
                  {!index.system && <DropIndex table={table} index={index} />}
                </TableCell>
              )}
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </TableScroll>
  );
}

/** "Drop" on an index: planned straight from the button (AC-7, AC-13). */
function DropIndex({ table, index }: { table: TableModel; index: IndexModel }) {
  const flow = useMigrationFlow();
  const button = useRef<HTMLButtonElement>(null);
  return (
    <Button
      ref={button}
      variant="ghost"
      size="sm"
      disabled={flow.planning}
      aria-label={`Drop index ${index.name}`}
      onClick={() =>
        flow.planFromMenu(
          {
            description: describe.dropIndex(index.name),
            operations: [dropIndex(table.name, index.name)],
          },
          { origin: button.current },
        )
      }
    >
      Drop
    </Button>
  );
}
