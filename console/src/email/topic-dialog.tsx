"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import { Controller, useForm } from "react-hook-form";
import { OrvanoApiError } from "orvano";
import type { EmailTopic } from "@orvano/management";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { TextField } from "@/auth/text-field";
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
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Textarea } from "@/components/ui/textarea";

import {
  createTopic,
  topicPatchOf,
  topicSchema,
  topicsKey,
  topicValuesOf,
  updateTopic,
  type TopicValues,
} from "./topics";

const serverFields = {
  key: "key",
  name: "name",
  description: "description",
  self_service: "selfService",
} as const;

/**
 * "New topic" and "Edit topic" (spec 0054, AC-1, AC-2): the key (new only; it never changes), the name, the
 * description and whether users may join it themselves. Edit sends only the changed fields.
 */
export function TopicDialog({
  project,
  open,
  onOpenChange,
  editing,
  onCloseAutoFocus,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  editing: EmailTopic | null;
  onCloseAutoFocus?: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const defaults = topicValuesOf(editing);
  const form = useForm<TopicValues>({
    resolver: zodResolver(topicSchema),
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
      if (editing) {
        const body = topicPatchOf(values, editing);
        // An empty PATCH is refused (AC-2): nothing changed, so there is nothing to send.
        if (Object.keys(body).length > 0) {
          await updateTopic(project, editing.key, body);
        }
      } else {
        const description = values.description.trim();
        await createTopic(project, {
          key: values.key.trim(),
          name: values.name.trim(),
          ...(description !== "" ? { description } : {}),
          self_service: values.selfService,
        });
      }
      await client.invalidateQueries({ queryKey: topicsKey(project) });
      form.reset(defaults);
      onOpenChange(false);
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "email.topic_exists"
      ) {
        form.setError("key", {
          type: "server",
          message: "This project already has a topic with this key.",
        });
        form.setFocus("key");
        return;
      }
      setMessage(applyProblem(form, error, serverFields));
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>
            {editing ? `Edit ${editing.name}` : "New topic"}
          </DialogTitle>
          <DialogDescription>
            {editing
              ? `Change how the ${editing.key} topic is shown to your users and whether they may join it themselves. The key never changes.`
              : "A list of users your app can email, such as news. Users join it themselves from your app, or a server key adds them."}
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
            {!editing && (
              <TextField
                label="Key"
                error={errors.key}
                errorId={`${id}-key-error`}
                help={{
                  id: `${id}-key-help`,
                  text: "What your code and the SDKs use, such as news. Lowercase letters, digits, _ and -. It never changes.",
                }}
              >
                <Input
                  id={`${id}-key`}
                  aria-invalid={errors.key ? true : undefined}
                  aria-describedby={`${id}-key-help ${id}-key-error`}
                  aria-required="true"
                  autoComplete="off"
                  spellCheck={false}
                  placeholder="news"
                  className="font-mono"
                  {...form.register("key")}
                />
              </TextField>
            )}
            <TextField
              label="Name"
              error={errors.name}
              errorId={`${id}-name-error`}
              help={{
                id: `${id}-name-help`,
                text: "Shown to your users, such as Product news.",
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
            <TextField
              label="Description (optional)"
              error={errors.description}
              errorId={`${id}-description-error`}
            >
              <Textarea
                id={`${id}-description`}
                rows={3}
                aria-invalid={errors.description ? true : undefined}
                aria-describedby={`${id}-description-error`}
                {...form.register("description")}
              />
            </TextField>
            <Controller
              control={form.control}
              name="selfService"
              render={({ field }) => (
                <div className="flex items-start gap-2">
                  <Checkbox
                    id={`${id}-self-service`}
                    ref={field.ref}
                    checked={field.value}
                    onCheckedChange={(on) => field.onChange(on === true)}
                    aria-describedby={`${id}-self-service-help`}
                    className="mt-0.5"
                  />
                  <div className="flex flex-col gap-0.5">
                    <Label
                      htmlFor={`${id}-self-service`}
                      className="text-small font-normal"
                    >
                      Users may subscribe themselves
                    </Label>
                    <p
                      id={`${id}-self-service-help`}
                      className="text-small text-ink-muted"
                    >
                      Off: the topic is hidden from users who are not on it, and
                      only a server key adds them. Anyone on it can always
                      leave.
                    </p>
                  </div>
                </div>
              )}
            />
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
              {editing ? "Save" : "Create topic"}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
