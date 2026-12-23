import { announce } from "@/palette/store";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import { Controller, useForm, useWatch } from "react-hook-form";
import { z } from "zod";
import { OrvanoApiError } from "orvano";
import type { Platform } from "@orvano/management";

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
import { Field, FieldGroup, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { nameSchema } from "@/projects/projects";

import {
  createPlatform,
  identifierHelp,
  platformsKey,
  platformTypeLabels,
  updatePlatform,
} from "./platforms";
/** The types a platform can have (spec 0012), in the picker's order. */
const types = ["web", "ios", "android"] as const;

const schema = z.object({
  type: z.enum(types),
  name: nameSchema,
  identifier: z.string().trim().min(1, "Enter an identifier."),
});

type Values = z.infer<typeof schema>;

const serverFields = {
  type: "type",
  name: "name",
  identifier: "identifier",
} as const;

/**
 * "Add platform" and "Edit platform" (spec 0012, "Settings page"): the type (add only; it never changes), the name
 * and the identifier, whose hint and placeholder follow the type. The server checks the identifier's rule; its
 * `detail` shows on the field.
 */
export function PlatformDialog({
  project,
  open,
  onOpenChange,
  editing,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  editing: Platform | null;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const defaults: Values = editing
    ? {
        // Orvano answers only the types above; the type is never sent on an edit.
        type: editing.type as Values["type"],
        name: editing.name,
        identifier: editing.identifier,
      }
    : { type: "web", name: "", identifier: "" };
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: defaults,
  });
  const { errors, isSubmitting } = form.formState;
  const type = useWatch({ control: form.control, name: "type" });

  const change = (next: boolean) => {
    if (!next && isSubmitting) {
      return;
    }
    if (!next) {
      form.reset(defaults);
      setMessage(null);
    }
    onOpenChange(next);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      if (editing) {
        await updatePlatform(project, editing.id, {
          name: values.name,
          identifier: values.identifier,
        });
      } else {
        await createPlatform(project, values);
      }
      await client.invalidateQueries({ queryKey: platformsKey(project) });
      announce(editing ? "Platform saved." : "Platform added.");
      form.reset(defaults);
      onOpenChange(false);
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "platform.identifier_taken"
      ) {
        form.setError("identifier", {
          type: "server",
          message: "This project already has this platform.",
        });
        form.setFocus("identifier");
        return;
      }
      setMessage(applyProblem(form, error, serverFields));
    }
  });

  const help = identifierHelp[type];
  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>
            {editing ? "Edit platform" : "Add platform"}
          </DialogTitle>
          <DialogDescription>
            {editing
              ? `A ${platformTypeLabels[editing.type]} platform. Its type never changes.`
              : "Register an app that may call this project: a web address, an iOS bundle id or an Android package name."}
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
            {!editing && (
              <Field>
                <FieldLabel htmlFor={`${id}-type`}>Type</FieldLabel>
                <Controller
                  control={form.control}
                  name="type"
                  render={({ field }) => (
                    <Select value={field.value} onValueChange={field.onChange}>
                      <SelectTrigger id={`${id}-type`} className="w-full">
                        <SelectValue />
                      </SelectTrigger>
                      <SelectContent>
                        {types.map((t) => (
                          <SelectItem key={t} value={t}>
                            {platformTypeLabels[t]}
                          </SelectItem>
                        ))}
                      </SelectContent>
                    </Select>
                  )}
                />
              </Field>
            )}
            <TextField
              label="Name"
              error={errors.name}
              errorId={`${id}-name-error`}
            >
              <Input
                id={`${id}-name`}
                aria-invalid={errors.name ? true : undefined}
                aria-describedby={`${id}-name-error`}
                aria-required="true"
                autoComplete="off"
                {...form.register("name")}
              />
            </TextField>
            <TextField
              label="Identifier"
              error={errors.identifier}
              errorId={`${id}-identifier-error`}
              help={{ id: `${id}-identifier-help`, text: help.hint }}
            >
              <Input
                id={`${id}-identifier`}
                aria-invalid={errors.identifier ? true : undefined}
                aria-describedby={`${id}-identifier-help ${id}-identifier-error`}
                aria-required="true"
                autoComplete="off"
                spellCheck={false}
                placeholder={help.placeholder}
                className="font-mono"
                {...form.register("identifier")}
              />
            </TextField>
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
              {editing ? "Save" : "Add platform"}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
