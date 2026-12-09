"use client";

import { AddIndexButton, IndexesTab } from "./indexes-tab";
import { PermissionsTab } from "./permissions-tab";
import { AddColumnButton, SchemaTab } from "./schema-tab";
import { TablePage } from "./table-page";

/** The Schema tab's page (spec 0034, AC-3). */
export function SchemaPage() {
  return (
    <TablePage
      actions={(props) =>
        props.canChange ? <AddColumnButton {...props} /> : null
      }
    >
      {(props) => <SchemaTab {...props} />}
    </TablePage>
  );
}

/** The Permissions tab's page (spec 0034, AC-8); the form starts again for another table. */
export function PermissionsPage() {
  return (
    <TablePage>
      {(props) => <PermissionsTab key={props.table.name} {...props} />}
    </TablePage>
  );
}

/** The Indexes tab's page (spec 0034, AC-7). */
export function IndexesPage() {
  return (
    <TablePage
      actions={(props) =>
        props.canChange ? <AddIndexButton {...props} /> : null
      }
    >
      {(props) => <IndexesTab {...props} />}
    </TablePage>
  );
}
