import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import { Controller, useForm, useWatch } from "react-hook-form";
import { OrvanoApiError } from "orvano";

import type { FunctionTrigger } from "@orvano/management";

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
import {
  Field,
  FieldError,
  FieldGroup,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { EventTypesField, type EventTypesQuery } from "@/webhooks/event-picker";
import { splitEvents } from "@/webhooks/webhooks";

import { isStale } from "../problems";
import {
  eventsOf,
  createTrigger,
  timeZones,
  triggerCreateOf,
  triggerPatchOf,
  triggerSchema,
  triggersKey,
  triggerValuesOf,
  updateTrigger,
  type TriggerValues,
} from "./triggers";

/** The server's field names, so a validation problem lands on its field (AC-19). */
const serverFields = {
  events: "patterns",
  cron: "cron",
  time_zone: "time_zone",
  description: "description",
  enabled: "enabled",
} as const;

/** The codes the server answers for one field. */
const fieldCodes: Record<string, keyof TriggerValues> = {
  "function_trigger.event_pattern_invalid": "patterns",
  "function_trigger.cron_invalid": "cron",
  "function_trigger.time_zone_invalid": "time_zone",
};

const kindLabels = { event: "Event", cron: "Schedule (cron)" } as const;

/**
 * "Add trigger" and "Edit trigger" (spec 0068, AC-13): the kind (Add only), the events or the cron line and time zone,
 * a description and on or off. Edit sends only changed fields and never the kind.
 */
export function TriggerDialog({
  project,
  name,
  open,
  onOpenChange,
  editing,
  types,
  onSaved,
  onCloseAutoFocus,
}: {
  project: string;
  name: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  editing: FunctionTrigger | null;
  types: EventTypesQuery;
  onSaved: (text: string) => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const zones = useMemo(() => timeZones(), []);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const typeNames = (types.data?.data ?? []).map((t) => t.type);
  const defaults = triggerValuesOf(editing, typeNames);
  const form = useForm<TriggerValues>({
    resolver: zodResolver(triggerSchema),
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
  const kind = useWatch({ control: form.control, name: "kind" });

  const close = () => {
    form.reset(defaults);
    setMessage(null);
    onOpenChange(false);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      if (editing) {
        const body = triggerPatchOf(values, editing);
        if (Object.keys(body).length > 0) {
          await updateTrigger(project, name, editing.id, body);
        }
        onSaved("The trigger was saved.");
      } else {
        await createTrigger(project, name, triggerCreateOf(values));
        onSaved("The trigger was added.");
      }
      await client.invalidateQueries({ queryKey: triggersKey(project, name) });
      close();
    } catch (error) {
      if (isStale(error)) {
        void client.invalidateQueries({ queryKey: triggersKey(project, name) });
      }
      if (error instanceof OrvanoApiError) {
        const field = fieldCodes[error.code];
        if (field) {
          form.setError(field, { type: "server", message: error.detail });
          form.setFocus(field);
          return;
        }
      }
      setMessage(applyProblem(form, error, serverFields));
    }
  });

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => !next && !isSubmitting && close()}
    >
      <DialogContent size="lg" onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>{editing ? "Edit trigger" : "Add trigger"}</DialogTitle>
          <DialogDescription>
            A trigger runs {name} by itself: on matching events of this project,
            or on a schedule.
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
            {editing ? (
              <div className="flex flex-col gap-1 text-small">
                <span className="font-medium text-ink">Kind</span>
                <span className="text-ink">{kindLabels[defaults.kind]}</span>
                <span className="text-ink-muted">
                  A trigger&apos;s kind never changes. To switch, delete this
                  trigger and add a new one.
                </span>
              </div>
            ) : (
              <Controller
                control={form.control}
                name="kind"
                render={({ field }) => (
                  <Field>
                    <FieldLabel htmlFor={`${id}-kind`}>Kind</FieldLabel>
                    <Select
                      value={field.value}
                      onValueChange={field.onChange}
                      disabled={isSubmitting}
                    >
                      <SelectTrigger
                        id={`${id}-kind`}
                        ref={field.ref}
                        className="w-full"
                      >
                        <SelectValue />
                      </SelectTrigger>
                      <SelectContent>
                        <SelectItem value="event">
                          {kindLabels.event}
                        </SelectItem>
                        <SelectItem value="cron">{kindLabels.cron}</SelectItem>
                      </SelectContent>
                    </Select>
                  </Field>
                )}
              />
            )}
            {kind === "event" ? (
              <>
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
                    text: "One per line, such as db.default.orders.created for one table or storage.avatars.* for one bucket, or * for every event.",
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
              </>
            ) : (
              <>
                <TextField
                  label="Cron line"
                  error={errors.cron}
                  errorId={`${id}-cron-error`}
                  help={{
                    id: `${id}-cron-help`,
                    text: "Five fields: minute, hour, day of month, month, day of week. 0 9 * * 1 runs every Monday at 9:00.",
                  }}
                >
                  <Input
                    id={`${id}-cron`}
                    aria-invalid={errors.cron ? true : undefined}
                    aria-describedby={`${id}-cron-help ${id}-cron-error`}
                    aria-required="true"
                    autoComplete="off"
                    spellCheck={false}
                    className="font-mono"
                    placeholder="0 9 * * *"
                    {...form.register("cron")}
                  />
                </TextField>
                <Controller
                  control={form.control}
                  name="time_zone"
                  render={({ field }) => (
                    <Field data-invalid={errors.time_zone ? true : undefined}>
                      <FieldLabel htmlFor={`${id}-zone`}>Time zone</FieldLabel>
                      <Select
                        value={field.value}
                        onValueChange={field.onChange}
                        disabled={isSubmitting}
                      >
                        <SelectTrigger
                          id={`${id}-zone`}
                          ref={field.ref}
                          className="w-full"
                          aria-invalid={errors.time_zone ? true : undefined}
                          aria-describedby={`${id}-zone-error`}
                        >
                          <SelectValue />
                        </SelectTrigger>
                        <SelectContent>
                          {(zones.includes(field.value)
                            ? zones
                            : [field.value, ...zones]
                          ).map((zone) => (
                            <SelectItem key={zone} value={zone}>
                              {zone}
                            </SelectItem>
                          ))}
                        </SelectContent>
                      </Select>
                      <FieldError id={`${id}-zone-error`}>
                        {errors.time_zone?.message}
                      </FieldError>
                    </Field>
                  )}
                />
              </>
            )}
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
                      Off: the trigger does not fire. Turned on again, it does
                      not fire for events that happened while it was off.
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
              onClick={close}
              disabled={isSubmitting}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting}>
              {isSubmitting && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              {editing ? "Save" : "Add trigger"}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
