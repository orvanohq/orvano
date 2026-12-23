import { Loader2, Plus, Trash2 } from "lucide-react";
import { useRouter } from "@/router/navigation";
import { useId, useRef, useState, type RefObject } from "react";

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
import { Field, FieldError, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { databaseNav } from "@/shell/nav";

import {
  ColumnFields,
  type ColumnErrors,
  type ColumnField,
} from "./column-fields";
import { alertMessage, focusFirstError, returnFocus } from "./column-dialog";
import {
  columnErrors,
  emptyColumn,
  tableNameProblem,
  toNewColumn,
  type ColumnFormValues,
} from "./column-shape";
import { columnFieldOf, operationPath, splitProblem } from "./field-errors";
import { useBucketNames } from "./buckets";
import { addColumn, createTable, describe } from "./operations";
import { useMigrationFlow } from "./review/use-migration-flow";
import { tableHref } from "./routes";
import { useSchema } from "./schema";

const maxColumns = 100;

/** A form field of the New table dialog: the name, or a field of column row `k` (`columns.k.name`). */
type NewTableField = "table" | `columns.${number}.${ColumnField}`;

/**
 * New table (spec 0034, AC-6): a name and any number of first columns, planned as one migration (`create_table`, then
 * one `add_column` per column in order). After apply the new table's Schema tab opens.
 */
export function NewTableDialog({
  project,
  database,
  open,
  onOpenChange,
  opener,
}: {
  project: string;
  /** The open database, where the table is made (spec 0094, AC-26). */
  database: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      {open && (
        <Body
          project={project}
          database={database}
          onOpenChange={onOpenChange}
          opener={opener}
        />
      )}
    </Dialog>
  );
}

function Body({
  project,
  database,
  onOpenChange,
  opener,
}: {
  project: string;
  database: string;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  const id = useId();
  const flow = useMigrationFlow();
  const buckets = useBucketNames();
  const router = useRouter();
  const schema = useSchema(project, database);
  const [name, setName] = useState("");
  const [columns, setColumns] = useState<ColumnFormValues[]>([]);
  const [errors, setErrors] = useState<Partial<Record<NewTableField, string>>>(
    {},
  );
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [busy, setBusy] = useState(false);
  const handedOver = useRef(false);
  // Keys that stay with a row when an earlier row is removed.
  const [keys, setKeys] = useState<number[]>([]);
  const nextKey = useRef(0);

  const existing = schema.data?.tables.map((t) => t.name) ?? [];
  const targets = [
    ...existing,
    ...(name && !existing.includes(name) ? [name] : []),
  ].sort();

  const rowErrors = (k: number): ColumnErrors => {
    const out: ColumnErrors = {};
    for (const [key, message] of Object.entries(errors)) {
      const match = /^columns\.(\d+)\.(.+)$/.exec(key);
      if (match && Number(match[1]) === k) {
        out[match[2] as ColumnField] = message;
      }
    }
    return out;
  };

  const focusFirst = (found: Partial<Record<NewTableField, string>>) => {
    if (found.table) {
      document.getElementById(`${id}-table`)?.focus();
      return;
    }
    for (let k = 0; k < columns.length; k++) {
      const row = Object.fromEntries(
        Object.entries(found)
          .filter(([key]) => key.startsWith(`columns.${k}.`))
          .map(([key, v]) => [key.split(".")[2], v]),
      ) as ColumnErrors;
      if (Object.keys(row).length > 0) {
        focusFirstError(`${id}-col-${keys[k]}`, row);
        return;
      }
    }
  };

  const submit = async () => {
    setMessage(null);
    const found: Partial<Record<NewTableField, string>> = {};
    const tableProblem = tableNameProblem(name);
    if (tableProblem) {
      found.table = tableProblem;
    } else if (existing.includes(name)) {
      found.table = "A table already has this name.";
    }
    const seen = new Set<string>();
    columns.forEach((column, k) => {
      for (const [field, msg] of Object.entries(columnErrors(column))) {
        found[`columns.${k}.${field as ColumnField}`] = msg;
      }
      if (column.name && seen.has(column.name)) {
        found[`columns.${k}.name`] ??=
          "Another column in this table has this name.";
      }
      seen.add(column.name);
    });
    setErrors(found);
    if (Object.keys(found).length > 0) {
      focusFirst(found);
      return;
    }

    setBusy(true);
    const error = await flow.plan(
      {
        description: describe.createTable(name),
        operations: [
          createTable(name),
          ...columns.map((c) => addColumn(name, toNewColumn(c))),
        ],
      },
      {
        origin: opener.current,
        onApplied: () => {
          router.push(
            tableHref(databaseNav.schema.route, project, database, name),
          );
          return "heading";
        },
      },
    );
    setBusy(false);
    if (error === null) {
      handedOver.current = true;
      onOpenChange(false);
      return;
    }
    const split = splitProblem<NewTableField>(error, (field) => {
      const path = operationPath(field);
      if (!path) {
        return undefined;
      }
      if (path.index === 0) {
        return path.name === "table" ? "table" : undefined;
      }
      const column = columnFieldOf(path.name) as ColumnField | undefined;
      return column && path.index - 1 < columns.length
        ? `columns.${path.index - 1}.${column}`
        : undefined;
    });
    setErrors(split.fields);
    setMessage(alertMessage(split.alert));
    focusFirst(split.fields);
  };

  return (
    <DialogContent
      size="xl"
      onCloseAutoFocus={(event) =>
        returnFocus(event, handedOver.current, opener)
      }
      onEscapeKeyDown={(event) => busy && event.preventDefault()}
      onInteractOutside={(event) => busy && event.preventDefault()}
    >
      <DialogHeader>
        <DialogTitle>New table</DialogTitle>
        <DialogDescription>
          Every table gets id, created_at, updated_at and owner_id. Add your own
          columns now or later; you review the migration before it runs.
        </DialogDescription>
      </DialogHeader>
      <form
        noValidate
        className="flex flex-col gap-5"
        onSubmit={(event) => {
          event.preventDefault();
          void submit();
        }}
      >
        <Field data-invalid={errors.table ? true : undefined}>
          <FieldLabel htmlFor={`${id}-table`}>Table name</FieldLabel>
          <Input
            id={`${id}-table`}
            value={name}
            disabled={busy}
            autoComplete="off"
            spellCheck={false}
            className="font-mono"
            aria-required="true"
            aria-invalid={errors.table ? true : undefined}
            aria-describedby={`${id}-table-error`}
            onChange={(event) => setName(event.target.value)}
          />
          <FieldError id={`${id}-table-error`}>{errors.table}</FieldError>
        </Field>

        {columns.map((column, k) => (
          <fieldset
            key={keys[k]}
            className="flex flex-col gap-3 rounded-md border border-border p-4"
          >
            <div className="flex items-center justify-between gap-2">
              <legend className="text-body-strong text-ink">
                Column {k + 1}
              </legend>
              <Button
                type="button"
                variant="ghost"
                size="sm"
                disabled={busy}
                onClick={() => {
                  setColumns(columns.filter((_, i) => i !== k));
                  setKeys(keys.filter((_, i) => i !== k));
                  setErrors({});
                }}
              >
                <Trash2 aria-hidden="true" data-icon="inline-start" />
                Remove column {k + 1}
              </Button>
            </div>
            <ColumnFields
              idPrefix={`${id}-col-${keys[k]}`}
              value={column}
              onChange={(next) =>
                setColumns(columns.map((c, i) => (i === k ? next : c)))
              }
              errors={rowErrors(k)}
              targets={targets}
              buckets={buckets.data}
              bucketsFailed={
                buckets.isError
                  ? {
                      error: buckets.error,
                      retry: () => void buckets.refetch(),
                    }
                  : undefined
              }
              mode="add"
              disabled={busy}
            />
          </fieldset>
        ))}
        <div>
          <Button
            type="button"
            variant="secondary"
            disabled={busy || columns.length >= maxColumns}
            onClick={() => {
              setColumns([...columns, emptyColumn]);
              setKeys([...keys, nextKey.current++]);
            }}
          >
            <Plus aria-hidden="true" data-icon="inline-start" />
            Add a column
          </Button>
        </div>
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
          <Button type="submit" disabled={busy}>
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            Review change
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  );
}
