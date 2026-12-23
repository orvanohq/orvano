import { Loader2 } from "lucide-react";
import { useRef, useState, type RefObject } from "react";

import type {
  ColumnModel,
  MigrationOperation,
  TableModel,
} from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";

import {
  ColumnFields,
  columnFieldId,
  type ColumnErrors,
  type ColumnField,
} from "./column-fields";
import {
  columnErrors,
  columnToForm,
  emptyColumn,
  readDefault,
  toNewColumn,
  type ColumnFormValues,
} from "./column-shape";
import {
  columnFieldOf,
  operationPath,
  splitProblem,
  type AlertEntry,
} from "./field-errors";
import {
  addColumn,
  alterColumn,
  changesAnything,
  describe,
  renameColumn,
  type ColumnChange,
} from "./operations";
import { useBucketNames } from "./buckets";
import { focusHeading, useMigrationFlow } from "./review/use-migration-flow";

/** The ordered field list, for focusing the first field with an error. */
const fieldOrder: ColumnField[] = [
  "name",
  "type",
  "required",
  "unique",
  "values",
  "references",
  "onDelete",
  "bucket",
  "onRowDelete",
  "defaultText",
];

/** Moves focus to the first field holding an error. */
export function focusFirstError(prefix: string, errors: ColumnErrors) {
  const first = fieldOrder.find((f) => errors[f] !== undefined);
  if (first) {
    document.getElementById(columnFieldId(prefix, first))?.focus();
  }
}

/** The alert of a dialog: the problem's words and every entry not on a field. */
export function alertMessage(
  alert: { title: string; body: string; entries: AlertEntry[] } | null,
): FormMessage | null {
  return alert
    ? {
        title: alert.title,
        body: (
          <>
            {alert.body}
            {alert.entries.length > 0 && (
              <ul className="mt-1 ml-4 list-disc">
                {alert.entries.map((e, i) => (
                  <li key={i}>{e.detail}</li>
                ))}
              </ul>
            )}
          </>
        ),
      }
    : null;
}

/**
 * A change dialog closing (WCAG 2.4.3): when its plan went to review, the review dialog holds focus and returns it to the
 * opener itself; otherwise focus goes back to the opener, or to the page heading when the opener is gone.
 */
export function returnFocus(
  event: Event,
  handedOver: boolean,
  opener: RefObject<HTMLElement | null>,
) {
  event.preventDefault();
  if (handedOver) {
    return;
  }
  if (opener.current?.isConnected) {
    opener.current.focus();
  } else {
    focusHeading();
  }
}

/** What Edit sends: a rename and the changed fields (AC-5), compared with the column as the dialog opened it. */
export function editChange(
  snapshot: ColumnFormValues,
  current: ColumnFormValues,
): { rename: string | null; change: ColumnChange } {
  const change: ColumnChange = {};
  if (current.required !== snapshot.required) {
    change.required = current.required;
  }
  if (
    current.defaultText !== snapshot.defaultText ||
    current.datetimeMode !== snapshot.datetimeMode
  ) {
    const result = readDefault(
      current.type,
      current.defaultText,
      current.datetimeMode,
      current.values,
    );
    if (result.kind === "value") {
      change.default = result.value;
    } else if (result.kind === "none") {
      change.drop_default = true;
    }
  }
  if (
    current.type === "enum" &&
    (current.values.length !== snapshot.values.length ||
      current.values.some((v, i) => v !== snapshot.values[i]))
  ) {
    change.values = current.values;
  }
  if (current.type === "relation" && current.onDelete !== snapshot.onDelete) {
    change.on_delete = current.onDelete;
  }
  if (current.type === "file") {
    if (current.bucket !== snapshot.bucket && current.bucket !== "") {
      change.bucket = current.bucket;
    }
    if (current.onRowDelete !== snapshot.onRowDelete) {
      change.on_row_delete = current.onRowDelete;
    }
  }
  return {
    rename: current.name !== snapshot.name ? current.name : null,
    change,
  };
}

/**
 * Add column and Edit column (spec 0034, AC-4 and AC-5). The fields are checked before sending; a plan that fails keeps
 * the dialog open with each error on its field and the rest in the alert; a plan that works hands over to the review.
 */
export function ColumnDialog({
  table,
  tables,
  column,
  open,
  onOpenChange,
  opener,
}: {
  table: TableModel;
  tables: readonly string[];
  /** The column to edit; absent to add one. */
  column?: ColumnModel;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      {open && (
        <ColumnDialogBody
          table={table}
          tables={tables}
          column={column}
          onOpenChange={onOpenChange}
          opener={opener}
        />
      )}
    </Dialog>
  );
}

function ColumnDialogBody({
  table,
  tables,
  column,
  onOpenChange,
  opener,
}: {
  table: TableModel;
  tables: readonly string[];
  column?: ColumnModel;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  const flow = useMigrationFlow();
  const buckets = useBucketNames();
  const mode = column ? "edit" : "add";
  // The column as the dialog opened, so a refetch while it is open does not move what "changed" means.
  const [snapshot] = useState(() =>
    column ? columnToForm(column) : emptyColumn,
  );
  const [values, setValues] = useState<ColumnFormValues>(snapshot);
  const [errors, setErrors] = useState<ColumnErrors>({});
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [busy, setBusy] = useState(false);
  const handedOver = useRef(false);
  const prefix = "column";

  const edit = column ? editChange(snapshot, values) : null;
  const nothingChanged =
    edit !== null && edit.rename === null && !changesAnything(edit.change);

  const submit = async () => {
    setMessage(null);
    const found = columnErrors(values, {
      checkName: mode === "add" || values.name !== snapshot.name,
      // A file column made before spec 0051 has no bucket; editing its name alone must not demand one.
      requireBucket: mode === "add",
    });
    setErrors(found);
    if (Object.keys(found).length > 0) {
      focusFirstError(prefix, found);
      return;
    }
    let operations: MigrationOperation[];
    let description: string;
    if (column && edit) {
      operations = [];
      if (edit.rename) {
        operations.push(renameColumn(table.name, column.name, edit.rename));
      }
      if (changesAnything(edit.change)) {
        operations.push(
          alterColumn(table.name, edit.rename ?? column.name, edit.change),
        );
      }
      description = describe.changeColumn(table.name, column.name);
    } else {
      operations = [addColumn(table.name, toNewColumn(values))];
      description = describe.addColumn(table.name, values.name);
    }

    setBusy(true);
    const error = await flow.plan(
      { description, operations },
      { origin: opener.current },
    );
    setBusy(false);
    if (error === null) {
      handedOver.current = true;
      onOpenChange(false);
      return;
    }
    const renamed = edit?.rename !== null && edit?.rename !== undefined;
    const split = splitProblem<ColumnField>(error, (field) => {
      const path = operationPath(field);
      if (!path) {
        return undefined;
      }
      if (mode === "edit" && renamed && path.index === 0) {
        return path.name === "new_name" ? "name" : undefined;
      }
      const expected = mode === "edit" && renamed ? 1 : 0;
      return path.index === expected
        ? (columnFieldOf(path.name) as ColumnField | undefined)
        : undefined;
    });
    setErrors(split.fields);
    setMessage(alertMessage(split.alert));
    focusFirstError(prefix, split.fields);
  };

  return (
    <DialogContent
      size="lg"
      onCloseAutoFocus={(event) =>
        returnFocus(event, handedOver.current, opener)
      }
      onEscapeKeyDown={(event) => busy && event.preventDefault()}
      onInteractOutside={(event) => busy && event.preventDefault()}
    >
      <DialogHeader>
        <DialogTitle>
          {column ? (
            <>
              Edit column{" "}
              <span className="font-mono">
                {table.name}.{column.name}
              </span>
            </>
          ) : (
            <>
              Add column to <span className="font-mono">{table.name}</span>
            </>
          )}
        </DialogTitle>
        <DialogDescription>
          You review the change as a migration before it runs.
        </DialogDescription>
      </DialogHeader>
      <form
        noValidate
        className="flex flex-col gap-4"
        onSubmit={(event) => {
          event.preventDefault();
          void submit();
        }}
      >
        <ColumnFields
          idPrefix={prefix}
          value={values}
          onChange={(next) => {
            setValues(next);
          }}
          errors={errors}
          targets={tables}
          buckets={buckets.data}
          bucketsFailed={
            buckets.isError
              ? { error: buckets.error, retry: () => void buckets.refetch() }
              : undefined
          }
          mode={mode}
          disabled={busy}
        />
        <FormAlert message={message} />
        <DialogFooter>
          <Button
            type="button"
            variant="secondary"
            disabled={busy}
            onClick={() => onOpenChange(false)}
          >
            Cancel
          </Button>
          <Button type="submit" disabled={busy || nothingChanged}>
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            {column ? "Save" : "Review change"}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  );
}
