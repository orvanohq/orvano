"use client";

import { Plus } from "lucide-react";
import { useRef, useState } from "react";

import { Button } from "@/components/ui/button";

import { AddColumnButton } from "../schema-tab";
import { TablePage } from "../table-page";

import { RowsTab, rowsReadOnlyNote } from "./rows-tab";

/**
 * The Rows tab's page (spec 0037, AC-1): "Add column" and "Insert row" in the header for developers, the Rows tab's
 * own viewer note, and the tab, which starts again for another table.
 */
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
            <Button ref={insertButton} onClick={openInsert}>
              <Plus aria-hidden="true" data-icon="inline-start" />
              Insert row
            </Button>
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
