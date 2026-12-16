import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useId, useState, type RefObject } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

import {
  applyProblem,
  baseField,
  fieldsOf,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { TextField } from "@/auth/text-field";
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
  Field,
  FieldDescription,
  FieldGroup,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { useRouter } from "@/router/navigation";

import { databaseNamePattern, isReservedDatabaseName } from "../database-name";
import { databaseHref } from "../routes";

import { createDatabase, databasesKey } from "./databases";

const schema = z.object({
  name: z
    .string()
    .trim()
    .min(1, "Enter a name.")
    .max(32, "At most 32 characters.")
    .regex(
      databaseNamePattern,
      "Start with a lowercase letter, then use lowercase letters, digits and _.",
    )
    .refine(
      (name) => !isReservedDatabaseName(name),
      "Orvano keeps this name for itself. Choose another.",
    ),
});

type Values = z.infer<typeof schema>;

const empty: Values = { name: "" };

/**
 * Create database (spec 0094, AC-26): a name, and the type, which is Postgres, the only one in this version. On success
 * the new database's table list opens.
 */
export function NewDatabaseDialog({
  project,
  open,
  onOpenChange,
  opener,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  const id = useId();
  const client = useQueryClient();
  const router = useRouter();
  const [navigated, setNavigated] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: empty,
  });
  const { errors, isSubmitting } = form.formState;

  const change = (next: boolean) => {
    if (!next && isSubmitting) {
      return;
    }
    if (!next) {
      form.reset(empty);
      setMessage(null);
    }
    onOpenChange(next);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const database = await createDatabase(project, values.name);
      await client.invalidateQueries({ queryKey: databasesKey(project) });
      form.reset(empty);
      setNavigated(true);
      onOpenChange(false);
      router.push(databaseHref(project, database.name));
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "db.database_exists"
      ) {
        form.setError("name", {
          type: "server",
          message: "This project already has a database with this name.",
        });
        form.setFocus("name");
        return;
      }
      setMessage(
        applyProblem(
          form,
          error,
          fieldsOf<Values>(error, (field) =>
            baseField(field) === "name" ? "name" : undefined,
          ),
        ),
      );
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (navigated) {
            setNavigated(false);
            return;
          }
          opener.current?.focus();
        }}
      >
        <DialogHeader>
          <DialogTitle>Create database</DialogTitle>
          <DialogDescription>
            A database has its own tables, rules, migrations and SQL console.
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
            <TextField
              label="Name"
              error={errors.name}
              errorId={`${id}-name-error`}
              help={{
                id: `${id}-name-help`,
                text: "Lowercase letters, digits and _, starting with a letter. It never changes.",
              }}
            >
              <Input
                id={`${id}-name`}
                aria-invalid={errors.name ? true : undefined}
                aria-describedby={`${id}-name-help ${id}-name-error`}
                aria-required="true"
                autoComplete="off"
                spellCheck={false}
                placeholder="analytics"
                className="font-mono"
                {...form.register("name")}
              />
            </TextField>
            <Field>
              <FieldLabel htmlFor={`${id}-type`}>Type</FieldLabel>
              <Select value="postgres" disabled={isSubmitting}>
                <SelectTrigger
                  id={`${id}-type`}
                  aria-describedby={`${id}-type-help`}
                  className="w-48"
                >
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="postgres">Postgres</SelectItem>
                </SelectContent>
              </Select>
              <FieldDescription id={`${id}-type-help`}>
                Postgres is the only type in this version.
              </FieldDescription>
            </Field>
          </FieldGroup>
          <FormAlert message={message} />
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              onClick={() => change(false)}
              disabled={isSubmitting}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting}>
              {isSubmitting && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Create database
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
