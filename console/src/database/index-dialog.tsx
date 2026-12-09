"use client";

import { Loader2, Plus, X } from "lucide-react";
import { useId, useRef, useState, type RefObject } from "react";

import type { TableModel } from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import {
  Field,
  FieldError,
  FieldLegend,
  FieldSet,
} from "@/components/ui/field";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";

import { alertMessage, returnFocus } from "./column-dialog";
import { operationPath, splitProblem } from "./field-errors";
import { createIndex, describe } from "./operations";
import { useMigrationFlow } from "./review/use-migration-flow";

/** At most this many columns in one index (spec 0028). */
export const maxIndexColumns = 8;

/** The columns an index may use (AC-7): every column of the table, system ones included, but not `json`. */
export function indexableColumns(table: TableModel): string[] {
  return table.columns.filter((c) => c.type !== "json").map((c) => c.name);
}

/** Add index (spec 0034, AC-7): 1 to 8 columns in order and unique; plans `create_index`. */
export function IndexDialog({
  table,
  open,
  onOpenChange,
  opener,
}: {
  table: TableModel;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      {open && (
        <Body table={table} onOpenChange={onOpenChange} opener={opener} />
      )}
    </Dialog>
  );
}

type Errors = {
  positions: (string | undefined)[];
  all?: string;
  unique?: string;
};

function Body({
  table,
  onOpenChange,
  opener,
}: {
  table: TableModel;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  const id = useId();
  const flow = useMigrationFlow();
  // The table as it was when the dialog opened (spec 0034, *Flows*).
  const [snapshot] = useState(table);
  const options = indexableColumns(snapshot);
  const [positions, setPositions] = useState<string[]>([""]);
  const [unique, setUnique] = useState(false);
  const [errors, setErrors] = useState<Errors>({ positions: [] });
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [busy, setBusy] = useState(false);
  const handedOver = useRef(false);
  const positionId = (j: number) => `${id}-position-${j}`;

  const check = (): Errors => {
    const found: Errors = { positions: positions.map(() => undefined) };
    positions.forEach((column, j) => {
      if (!column) {
        found.positions[j] = "Choose a column.";
      } else if (positions.indexOf(column) !== j) {
        found.positions[j] = "This column is already in the index.";
      }
    });
    return found;
  };

  const focusFirst = (found: Errors) => {
    const j = found.positions.findIndex((e) => e !== undefined);
    if (j >= 0) {
      document.getElementById(positionId(j))?.focus();
    } else if (found.unique) {
      document.getElementById(`${id}-unique`)?.focus();
    } else if (found.all) {
      document.getElementById(positionId(0))?.focus();
    }
  };

  const submit = async () => {
    setMessage(null);
    const found = check();
    setErrors(found);
    if (found.positions.some((e) => e !== undefined)) {
      focusFirst(found);
      return;
    }
    setBusy(true);
    const failure = await flow.plan(
      {
        description: describe.addIndex(snapshot.name, positions),
        operations: [createIndex(snapshot.name, positions, unique)],
      },
      { origin: opener.current },
    );
    setBusy(false);
    if (failure === null) {
      handedOver.current = true;
      onOpenChange(false);
      return;
    }
    const split = splitProblem<string>(failure, (field) => {
      const path = operationPath(field);
      if (!path || path.index !== 0) {
        return undefined;
      }
      if (path.name === "unique") {
        return "unique";
      }
      if (path.name === "columns") {
        const position = /^\[(\d+)\]/.exec(path.rest);
        return position ? `position-${position[1]}` : "columns";
      }
      return undefined;
    });
    const next: Errors = {
      positions: positions.map((_, j) => split.fields[`position-${j}`]),
      all: split.fields.columns,
      unique: split.fields.unique,
    };
    setErrors(next);
    setMessage(alertMessage(split.alert));
    focusFirst(next);
  };

  return (
    <DialogContent
      onCloseAutoFocus={(event) =>
        returnFocus(event, handedOver.current, opener)
      }
      onEscapeKeyDown={(event) => busy && event.preventDefault()}
      onInteractOutside={(event) => busy && event.preventDefault()}
    >
      <DialogHeader>
        <DialogTitle>
          Add index on <span className="font-mono">{snapshot.name}</span>
        </DialogTitle>
        <DialogDescription>
          An index makes lookups by these columns fast. A unique index also
          refuses two rows with the same values.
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
        <FieldSet>
          <FieldLegend>Columns, in order</FieldLegend>
          <ol className="flex flex-col gap-3">
            {positions.map((column, j) => {
              const error = errors.positions[j];
              return (
                <li key={j}>
                  <Field data-invalid={error ? true : undefined}>
                    <div className="flex items-center gap-2">
                      <label htmlFor={positionId(j)} className="sr-only">
                        Column {j + 1}
                      </label>
                      <span
                        aria-hidden="true"
                        className="w-5 shrink-0 text-right text-small text-ink-muted"
                      >
                        {j + 1}.
                      </span>
                      <Select
                        value={column || undefined}
                        disabled={busy}
                        onValueChange={(next) =>
                          setPositions((list) =>
                            list.map((c, k) => (k === j ? next : c)),
                          )
                        }
                      >
                        <SelectTrigger
                          id={positionId(j)}
                          className="w-full font-mono"
                          aria-invalid={error ? true : undefined}
                          aria-describedby={`${positionId(j)}-error`}
                        >
                          <SelectValue placeholder="Choose a column" />
                        </SelectTrigger>
                        <SelectContent>
                          {options.map((name) => (
                            <SelectItem
                              key={name}
                              value={name}
                              className="font-mono"
                            >
                              {name}
                            </SelectItem>
                          ))}
                        </SelectContent>
                      </Select>
                      {positions.length > 1 && (
                        <Button
                          type="button"
                          variant="ghost"
                          size="icon-sm"
                          disabled={busy}
                          aria-label={`Remove column ${j + 1}`}
                          onClick={() => {
                            setPositions((list) =>
                              list.filter((_, k) => k !== j),
                            );
                            setErrors((e) => ({
                              ...e,
                              positions: e.positions.filter((_, k) => k !== j),
                            }));
                            requestAnimationFrame(() =>
                              document
                                .getElementById(positionId(Math.max(0, j - 1)))
                                ?.focus(),
                            );
                          }}
                        >
                          <X aria-hidden="true" />
                        </Button>
                      )}
                    </div>
                    <FieldError id={`${positionId(j)}-error`}>
                      {error}
                    </FieldError>
                  </Field>
                </li>
              );
            })}
          </ol>
          {errors.all && <FieldError>{errors.all}</FieldError>}
          {positions.length < maxIndexColumns && (
            <Button
              type="button"
              variant="secondary"
              size="sm"
              className="self-start"
              disabled={busy}
              onClick={() => {
                const j = positions.length;
                setPositions((list) => [...list, ""]);
                requestAnimationFrame(() =>
                  document.getElementById(positionId(j))?.focus(),
                );
              }}
            >
              <Plus aria-hidden="true" data-icon="inline-start" />
              Add a column
            </Button>
          )}
        </FieldSet>
        <div className="flex items-start gap-3">
          <Checkbox
            id={`${id}-unique`}
            checked={unique}
            disabled={busy}
            className="mt-0.5"
            aria-describedby={`${id}-unique-help ${id}-unique-error`}
            aria-invalid={errors.unique ? true : undefined}
            onCheckedChange={(next) => setUnique(next === true)}
          />
          <div className="flex flex-col gap-0.5">
            <label
              htmlFor={`${id}-unique`}
              className="text-body font-medium text-ink"
            >
              Unique
            </label>
            <p id={`${id}-unique-help`} className="text-small text-ink-muted">
              No two rows may hold the same values in these columns. Planning
              fails if rows already do.
            </p>
            <FieldError id={`${id}-unique-error`}>{errors.unique}</FieldError>
          </div>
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
