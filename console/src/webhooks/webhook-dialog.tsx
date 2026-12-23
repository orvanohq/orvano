import { announce } from "@/palette/store";
import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useEffect, useId, useRef, useState } from "react";
import { Controller, useForm } from "react-hook-form";
import { OrvanoApiError } from "orvano";
import type { Webhook } from "@orvano/management";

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
import { FieldError, FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Textarea } from "@/components/ui/textarea";
import { ApiKeySecret } from "@/project-settings/api-key-secret";

import { EventTypesField, type EventTypesQuery } from "./event-picker";
import {
  createWebhook,
  eventsOf,
  splitEvents,
  updateWebhook,
  webhookPatchOf,
  webhookSchema,
  webhooksKey,
  webhookValuesOf,
  type WebhookValues,
} from "./webhooks";

const serverFields = {
  url: "url",
  events: "patterns",
  description: "description",
  enabled: "enabled",
} as const;

/** The codes the server answers for one field, so their messages land on that field. */
const fieldCodes: Record<string, keyof WebhookValues> = {
  "webhook.url_invalid": "url",
  "webhook.url_not_allowed": "url",
  "webhook.event_pattern_invalid": "patterns",
};

/**
 * "Add webhook" and "Edit webhook" (spec 0057, AC-23): the URL, the event picker, free patterns, a description and,
 * when editing, on or off. A create shows the secret once in the same dialog; while it shows, only "Done" closes it,
 * and the secret lives in this component's state alone. Edit sends only the changed fields.
 */
export function WebhookDialog({
  project,
  open,
  onOpenChange,
  editing,
  types,
  onCloseAutoFocus,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  editing: Webhook | null;
  types: EventTypesQuery;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [secret, setSecret] = useState<string | null>(null);
  const typeNames = (types.data?.data ?? []).map((t) => t.type);
  const defaults = webhookValuesOf(editing, typeNames);
  const form = useForm<WebhookValues>({
    resolver: zodResolver(webhookSchema),
    defaultValues: defaults,
  });
  const { errors, isSubmitting } = form.formState;
  // The types can arrive after the dialog opened: they move from the patterns to the picker, over nothing typed since.
  const typesRead = types.data !== undefined;
  const latest = useRef(defaults);
  const known = useRef(typeNames);
  useEffect(() => {
    latest.current = defaults;
    known.current = typeNames;
  });
  useEffect(() => {
    if (typesRead) {
      // What the person sees now is what moves, so an event they took out of the text stays out.
      const { events, patterns } = splitEvents(
        eventsOf(form.getValues()),
        known.current,
      );
      form.reset(latest.current, { keepDirtyValues: true });
      form.setValue("events", events, { shouldDirty: true });
      form.setValue("patterns", patterns, { shouldDirty: true });
    }
  }, [typesRead, form]);
  const create = useMutation({
    mutationFn: (values: WebhookValues) => {
      const description = values.description.trim();
      return createWebhook(project, {
        url: values.url.trim(),
        events: eventsOf(values),
        ...(description !== "" ? { description } : {}),
      });
    },
    gcTime: 0,
  });

  const close = () => {
    form.reset(defaults);
    setMessage(null);
    setSecret(null);
    create.reset();
    onOpenChange(false);
  };

  const change = (next: boolean) => {
    // While the secret shows, only "Done" closes the dialog.
    if (next || isSubmitting || secret !== null) {
      return;
    }
    close();
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      if (editing) {
        const body = webhookPatchOf(values, editing);
        if (Object.keys(body).length > 0) {
          await updateWebhook(project, editing.id, body);
        }
        await client.invalidateQueries({ queryKey: webhooksKey(project) });
        announce("Webhook saved.");
        close();
        return;
      }
      const made = await create.mutateAsync(values);
      await client.invalidateQueries({ queryKey: webhooksKey(project) });
      setSecret(made.secret ?? "");
      announce("Webhook added.");
    } catch (error) {
      if (error instanceof OrvanoApiError) {
        const field = fieldCodes[error.code];
        if (field) {
          form.setError(field, { type: "server", message: error.detail });
          form.setFocus(field === "patterns" ? "patterns" : "url");
          return;
        }
        if (error.code === "webhook.limit_reached") {
          setMessage({ title: error.detail, body: error.hint });
          return;
        }
      }
      setMessage(applyProblem(form, error, serverFields));
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent
        size="lg"
        showCloseButton={secret === null}
        onEscapeKeyDown={(event) => secret !== null && event.preventDefault()}
        onInteractOutside={(event) => secret !== null && event.preventDefault()}
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <DialogHeader>
          <DialogTitle>
            {secret !== null
              ? "Your webhook's signing secret"
              : editing
                ? "Edit webhook"
                : "Add webhook"}
          </DialogTitle>
          <DialogDescription>
            {secret !== null
              ? "Copy the secret into your server's settings now. Your server checks each request's signature with it."
              : "Orvano posts each matching event of this project to the URL, signed in the Standard Webhooks format."}
          </DialogDescription>
        </DialogHeader>
        {secret !== null ? (
          <>
            <ApiKeySecret
              secret={secret}
              label="Signing secret"
              noun="secret"
            />
            <DialogFooter>
              <Button type="button" onClick={close}>
                Done
              </Button>
            </DialogFooter>
          </>
        ) : (
          <form noValidate onSubmit={submit} className="flex flex-col gap-4">
            <FieldGroup>
              <TextField
                label="URL"
                error={errors.url}
                errorId={`${id}-url-error`}
                help={{
                  id: `${id}-url-help`,
                  text: "A public HTTPS address of your server. Private and local addresses are refused.",
                }}
              >
                <Input
                  id={`${id}-url`}
                  type="url"
                  inputMode="url"
                  aria-invalid={errors.url ? true : undefined}
                  aria-describedby={`${id}-url-help ${id}-url-error`}
                  aria-required="true"
                  autoComplete="off"
                  spellCheck={false}
                  placeholder="https://api.example.com/orvano"
                  {...form.register("url")}
                />
              </TextField>
              <div className="flex flex-col gap-1">
                <Controller
                  control={form.control}
                  name="events"
                  render={({ field }) => (
                    <EventTypesField
                      id={`${id}-type`}
                      query={types}
                      value={field.value}
                      onChange={field.onChange}
                      describedBy={`${id}-events-error`}
                      invalid={errors.events !== undefined}
                    />
                  )}
                />
                <FieldError id={`${id}-events-error`}>
                  {errors.events?.message}
                </FieldError>
              </div>
              <TextField
                label="More patterns (optional)"
                error={errors.patterns}
                errorId={`${id}-patterns-error`}
                help={{
                  id: `${id}-patterns-help`,
                  text: "One per line, such as db.default.posts.* for one table or storage.avatars.* for one bucket, or * for everything.",
                }}
              >
                <Textarea
                  id={`${id}-patterns`}
                  rows={2}
                  aria-invalid={errors.patterns ? true : undefined}
                  aria-describedby={`${id}-patterns-help ${id}-patterns-error`}
                  spellCheck={false}
                  className="font-mono"
                  {...form.register("patterns")}
                />
              </TextField>
              <TextField
                label="Description (optional)"
                error={errors.description}
                errorId={`${id}-description-error`}
              >
                <Input
                  id={`${id}-description`}
                  aria-invalid={errors.description ? true : undefined}
                  aria-describedby={`${id}-description-error`}
                  autoComplete="off"
                  {...form.register("description")}
                />
              </TextField>
              {editing && (
                <Controller
                  control={form.control}
                  name="enabled"
                  render={({ field }) => (
                    <div className="flex items-start gap-2">
                      <Checkbox
                        id={`${id}-enabled`}
                        ref={field.ref}
                        checked={field.value}
                        onCheckedChange={(on) => field.onChange(on === true)}
                        aria-describedby={`${id}-enabled-help`}
                        className="mt-0.5"
                      />
                      <div className="flex flex-col gap-0.5">
                        <Label
                          htmlFor={`${id}-enabled`}
                          className="text-small font-normal"
                        >
                          On
                        </Label>
                        <p
                          id={`${id}-enabled-help`}
                          className="text-small text-ink-muted"
                        >
                          Off: events are not sent, and messages still waiting
                          are canceled.
                        </p>
                      </div>
                    </div>
                  )}
                />
              )}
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
                {editing ? "Save" : "Add webhook"}
              </Button>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
}
