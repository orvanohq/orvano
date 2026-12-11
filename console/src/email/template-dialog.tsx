"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useRouter } from "next/navigation";
import { useId, useState } from "react";
import { useForm } from "react-hook-form";
import { OrvanoApiError } from "orvano";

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
import { emailTemplatePage } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

import {
  createEmailTemplate,
  emailTemplatesKey,
  newTemplateSchema,
  type NewTemplateValues,
} from "./templates";

const defaults: NewTemplateValues = { key: "", name: "" };

/** The editor's address for one template. */
export function templateHref(project: string, key: string): string {
  return `${projectHref(emailTemplatePage.route, project)}&key=${encodeURIComponent(key)}`;
}

/**
 * "New template" (spec 0056, AC-20): the key and the name. The template starts with the name as its subject and a
 * short sample text, and its editor opens next.
 */
export function TemplateDialog({
  project,
  open,
  onOpenChange,
  onCloseAutoFocus,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onCloseAutoFocus?: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const router = useRouter();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<NewTemplateValues>({
    resolver: zodResolver(newTemplateSchema),
    defaultValues: defaults,
  });
  const { errors, isSubmitting } = form.formState;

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
      const created = await createEmailTemplate(
        project,
        values.key,
        values.name,
      );
      await client.invalidateQueries({ queryKey: emailTemplatesKey(project) });
      form.reset(defaults);
      onOpenChange(false);
      router.push(templateHref(project, created.key));
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "email.template_exists"
      ) {
        form.setError("key", {
          type: "server",
          message: "This project already has a template with this key.",
        });
        form.setFocus("key");
        return;
      }
      setMessage(
        applyProblem(form, error, { key: "key", name: "name" }, (problem) =>
          problem.code === "email.template_limit_reached"
            ? { title: "Template limit reached", body: problem.detail }
            : null,
        ),
      );
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>New template</DialogTitle>
          <DialogDescription>
            An email your app sends by key, with variables of your own such as{" "}
            {"{{order_id}}"}. It starts with a sample text, which you edit next.
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
            <TextField
              label="Key"
              error={errors.key}
              errorId={`${id}-key-error`}
              help={{
                id: `${id}-key-help`,
                text: "What your code and the SDKs use, such as order_shipped. Lowercase letters, digits, _ and -. It never changes.",
              }}
            >
              <Input
                id={`${id}-key`}
                aria-invalid={errors.key ? true : undefined}
                aria-describedby={`${id}-key-help ${id}-key-error`}
                aria-required="true"
                autoComplete="off"
                spellCheck={false}
                placeholder="order_shipped"
                className="font-mono"
                {...form.register("key")}
              />
            </TextField>
            <TextField
              label="Name"
              error={errors.name}
              errorId={`${id}-name-error`}
              help={{
                id: `${id}-name-help`,
                text: "For you and your team, such as Order shipped. It is also the first subject.",
              }}
            >
              <Input
                id={`${id}-name`}
                aria-invalid={errors.name ? true : undefined}
                aria-describedby={`${id}-name-help ${id}-name-error`}
                aria-required="true"
                autoComplete="off"
                {...form.register("name")}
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
              Create template
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
