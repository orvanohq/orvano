"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState, type RefObject } from "react";
import { useForm, useWatch } from "react-hook-form";

import {
  applyProblem,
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
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";

import {
  secretSchema,
  secretsKey,
  setSecret,
  type SecretValues,
} from "./secrets";

/**
 * Add secret and Change value (spec 0068, AC-15). The value lives only in this form: the mutation keeps nothing
 * (`gcTime: 0`), the form resets on close, and no answer carries it. `name` set means Change value (name fixed).
 */
export function SecretDialog({
  project,
  name,
  known,
  open,
  onOpenChange,
  opener,
  onSaved,
}: {
  project: string;
  name: string | null;
  known: readonly string[];
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
  onSaved: (name: string, replaced: boolean) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const empty = { name: name ?? "", value: "" };
  const form = useForm<SecretValues>({
    resolver: zodResolver(secretSchema),
    defaultValues: empty,
    mode: "onChange",
  });
  const { errors } = form.formState;
  const typed = useWatch({ control: form.control, name: "name" });
  const replacing = name !== null || known.includes(typed);
  const save = useMutation({
    mutationFn: (values: SecretValues) =>
      setSecret(project, values.name, values.value),
    gcTime: 0,
  });
  const busy = save.isPending;

  const change = (next: boolean) => {
    if (!next && busy) {
      return;
    }
    if (!next) {
      form.reset(empty);
      save.reset();
      setMessage(null);
    }
    onOpenChange(next);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      await save.mutateAsync(values);
      save.reset();
      form.reset(empty);
      await client.invalidateQueries({ queryKey: secretsKey(project) });
      onOpenChange(false);
      onSaved(values.name, replacing);
    } catch (error) {
      save.reset();
      setMessage(applyProblem(form, error, { name: "name", value: "value" }));
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          opener.current?.focus();
        }}
      >
        <DialogHeader>
          <DialogTitle>
            {name ? `Change the value of ${name}` : "Add secret"}
          </DialogTitle>
          <DialogDescription>
            Every function of this project gets it as an environment variable
            from its next call. Nobody can read the value back, here or through
            the API.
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
                text: "Letters, digits and _. Names are case sensitive.",
              }}
            >
              <Input
                id={`${id}-name`}
                readOnly={name !== null}
                aria-invalid={errors.name ? true : undefined}
                aria-describedby={`${id}-name-help ${id}-name-error`}
                aria-required="true"
                autoComplete="off"
                spellCheck={false}
                placeholder="STRIPE_KEY"
                className="font-mono"
                {...form.register("name")}
              />
            </TextField>
            <TextField
              label="Value"
              error={errors.value}
              errorId={`${id}-value-error`}
              help={{
                id: `${id}-value-help`,
                text: "Up to 32,768 bytes. It can span lines.",
              }}
            >
              <Textarea
                id={`${id}-value`}
                rows={4}
                aria-invalid={errors.value ? true : undefined}
                aria-describedby={`${id}-value-help ${id}-value-error`}
                aria-required="true"
                autoComplete="off"
                autoCorrect="off"
                autoCapitalize="off"
                spellCheck={false}
                data-1p-ignore
                className="font-mono"
                {...form.register("value")}
              />
            </TextField>
          </FieldGroup>
          {name === null && replacing && (
            <p className="rounded-md border border-warning bg-warning-subtle px-3 py-2 text-small text-ink">
              A secret named {typed} exists. Saving replaces its value.
            </p>
          )}
          <FormAlert message={message} />
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              onClick={() => change(false)}
              disabled={busy}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={busy}>
              {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
              {replacing ? "Replace value" : "Add secret"}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
