"use client";

import { Loader2 } from "lucide-react";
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

import { alertMessage, returnFocus } from "./column-dialog";
import { tableNameProblem } from "./column-shape";
import { operationPath, splitProblem } from "./field-errors";
import { describe, renameTable } from "./operations";
import { useMigrationFlow, type FocusAfter } from "./review/use-migration-flow";

/** Rename table (spec 0034, AC-6): one new name; after apply the page moves to it (`onApplied`). */
export function RenameTableDialog({
  table,
  open,
  onOpenChange,
  opener,
  onApplied,
}: {
  project: string;
  table: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
  onApplied: (newName: string) => Promise<FocusAfter>;
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      {open && (
        <Body
          table={table}
          onOpenChange={onOpenChange}
          opener={opener}
          onApplied={onApplied}
        />
      )}
    </Dialog>
  );
}

function Body({
  table,
  onOpenChange,
  opener,
  onApplied,
}: {
  table: string;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
  onApplied: (newName: string) => Promise<FocusAfter>;
}) {
  const id = useId();
  const flow = useMigrationFlow();
  const [name, setName] = useState(table);
  const [error, setError] = useState<string | undefined>();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [busy, setBusy] = useState(false);
  const handedOver = useRef(false);

  const submit = async () => {
    setMessage(null);
    const problem = tableNameProblem(name);
    setError(problem ?? undefined);
    if (problem) {
      document.getElementById(`${id}-name`)?.focus();
      return;
    }
    setBusy(true);
    const failure = await flow.plan(
      {
        description: describe.renameTable(table, name),
        operations: [renameTable(table, name)],
      },
      { origin: opener.current, onApplied: () => onApplied(name) },
    );
    setBusy(false);
    if (failure === null) {
      handedOver.current = true;
      onOpenChange(false);
      return;
    }
    const split = splitProblem<"name">(failure, (field) =>
      operationPath(field)?.name === "new_name" ? "name" : undefined,
    );
    setError(split.fields.name);
    setMessage(alertMessage(split.alert));
    if (split.fields.name) {
      document.getElementById(`${id}-name`)?.focus();
    }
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
          Rename <span className="font-mono">{table}</span>
        </DialogTitle>
        <DialogDescription>
          Apps and queries that use the old name break. Relations that point at
          this table follow the new name.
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
        <Field data-invalid={error ? true : undefined}>
          <FieldLabel htmlFor={`${id}-name`}>New name</FieldLabel>
          <Input
            id={`${id}-name`}
            value={name}
            disabled={busy}
            autoComplete="off"
            spellCheck={false}
            className="font-mono"
            aria-invalid={error ? true : undefined}
            aria-describedby={`${id}-name-error`}
            onChange={(event) => setName(event.target.value)}
          />
          <FieldError id={`${id}-name-error`}>{error}</FieldError>
        </Field>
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
          <Button type="submit" disabled={busy || name === table}>
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            Review change
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  );
}
