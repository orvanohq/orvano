import { Plus } from "lucide-react";
import { useRef, useState, type RefObject } from "react";

import { Button } from "@/components/ui/button";
import { usePaletteAction } from "@/palette/intent";

import { AddColumnButton } from "../schema-tab";
import { TablePage } from "../table-page";

import { RowsTab, rowsReadOnlyNote } from "./rows-tab";

/**
 * The Rows tab's page (spec 0037, AC-1): "Add column" and "Insert row" in the header for developers, the Rows tab's
 * own viewer note, and the tab, which starts again for another table.
 */
/** "Insert row", which the command palette's Insert row also opens (spec 0088). */
function InsertRowButton({
  table,
  button,
  onInsert,
}: {
  table: string;
  button: RefObject<HTMLButtonElement | null>;
  onInsert: () => void;
}) {
  usePaletteAction("database.insert_row", onInsert, {
    enabled: true,
    target: table,
  });
  return (
    <Button ref={button} onClick={onInsert}>
      <Plus aria-hidden="true" data-icon="inline-start" />
      Insert row
    </Button>
  );
}

export function RowsPage() {
  const [insertKey, setInsertKey] = useState<number | null>(null);
  const opened = useRef(0);
  const insertButton = useRef<HTMLButtonElement>(null);
  const openInsert = () => setInsertKey(++opened.current);

  return (
    <TablePage
      readOnlyNote={rowsReadOnlyNote}
      actions={(props) =>
        props.canChange ? (
          <>
            <AddColumnButton {...props} />
            <InsertRowButton
              table={props.table.name}
              button={insertButton}
              onInsert={openInsert}
            />
          </>
        ) : null
      }
    >
      {(props) => (
        <RowsTab
          key={props.table.name}
          {...props}
          insertKey={insertKey}
          onInsert={openInsert}
          onInsertClose={() => setInsertKey(null)}
          insertButton={insertButton}
        />
      )}
    </TablePage>
  );
}
