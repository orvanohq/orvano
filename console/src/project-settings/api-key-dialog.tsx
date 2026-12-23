import { announce } from "@/palette/store";
import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import { Controller, useForm, useWatch } from "react-hook-form";
import { z } from "zod";
import { OrvanoApiError } from "orvano";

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
import { nameSchema } from "@/projects/projects";

import { ApiKeySecret } from "./api-key-secret";
import {
  apiKeysKey,
  apiScopes,
  createApiKey,
  expiresAtOf,
  expiryChoices,
  forwardScope,
  scopeGroups,
  workScopes,
  type ApiScope,
  type ExpiryChoice,
} from "./api-keys";

function today(): string {
  const now = new Date();
  const pad = (n: number) => String(n).padStart(2, "0");
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

const schema = z
  .object({
    name: nameSchema,
    scopes: z.array(z.enum(apiScopes)).min(1, "Choose at least one scope."),
    expiry: z.enum(["30", "90", "365", "custom", "never"]),
    customDate: z.string(),
  })
  .superRefine((values, context) => {
    if (values.scopes.includes(forwardScope) && values.scopes.length > 1) {
      context.addIssue({
        code: "custom",
        path: ["scopes"],
        message: "A forwarding key holds no other scope.",
      });
    }
    if (values.expiry !== "custom") {
      return;
    }
    if (!/^\d{4}-\d{2}-\d{2}$/.test(values.customDate)) {
      context.addIssue({
        code: "custom",
        path: ["customDate"],
        message: "Choose a date.",
      });
      return;
    }
    if (values.customDate < today()) {
      context.addIssue({
        code: "custom",
        path: ["customDate"],
        message: "Choose today or a later date.",
      });
    }
    const latest = new Date();
    latest.setFullYear(latest.getFullYear() + 10);
    if (new Date(expiresAtOf("custom", values.customDate) ?? 0) > latest) {
      context.addIssue({
        code: "custom",
        path: ["customDate"],
        message: "Choose a date at most 10 years ahead.",
      });
    }
  });

type Values = z.infer<typeof schema>;

const defaults: Values = {
  name: "",
  scopes: [],
  expiry: "90",
  customDate: "",
};

const serverFields = {
  name: "name",
  scopes: "scopes",
  expires_at: "customDate",
} as const;

/**
 * "Create API key" (spec 0013, AC-19): a name, the sixteen work scopes grouped by service with "Select all" and "Clear",
 * and the forwarding scope on its own, which clears the others and is cleared by them (spec 0026, AC-15),
 * and an expiry with 90 days chosen first. On `201` the same dialog shows the secret once; while it shows, only
 * "Done" closes the dialog, and the secret lives in this component's state alone.
 */
export function ApiKeyDialog({
  project,
  open,
  onOpenChange,
  onCloseAutoFocus,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  /** Gives focus back to the control that opened the dialog, which is not a `DialogTrigger`. */
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [secret, setSecret] = useState<string | null>(null);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: defaults,
  });
  const { errors, isSubmitting } = form.formState;
  const expiry = useWatch({ control: form.control, name: "expiry" });
  const create = useMutation({
    mutationFn: (values: Values) =>
      createApiKey(project, {
        name: values.name,
        scopes: values.scopes,
        expires_at: expiresAtOf(values.expiry, values.customDate),
      }),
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
      const key = await create.mutateAsync(values);
      await client.invalidateQueries({ queryKey: apiKeysKey(project) });
      setSecret(key.secret ?? "");
      announce("API key created.");
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "api_key.limit_reached"
      ) {
        setMessage({ title: error.detail, body: error.hint });
        return;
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
            {secret === null ? "Create API key" : "Your new API key"}
          </DialogTitle>
          <DialogDescription>
            {secret === null
              ? "A server key for your backend. It may call only what its scopes allow, and it skips permission rules."
              : "Copy the key now and keep it on your server. Never put it in an app or a web page."}
          </DialogDescription>
        </DialogHeader>
        {secret !== null ? (
          <>
            <ApiKeySecret secret={secret} />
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
                  placeholder="Backend"
                  {...form.register("name")}
                />
              </TextField>
              <Controller
                control={form.control}
                name="scopes"
                render={({ field }) => {
                  const chosen = new Set<ApiScope>(field.value);
                  const toggle = (scope: ApiScope, on: boolean) => {
                    // Spec 0026: the forwarding scope stands alone, so choosing it clears the rest, and the reverse.
                    const next = new Set(
                      on && scope === forwardScope
                        ? []
                        : [...chosen].filter((s) => !on || s !== forwardScope),
                    );
                    if (on) {
                      next.add(scope);
                    } else {
                      next.delete(scope);
                    }
                    field.onChange(apiScopes.filter((s) => next.has(s)));
                  };
                  return (
                    <fieldset
                      className="flex flex-col gap-2"
                      aria-describedby={`${id}-scopes-help ${id}-scopes-error`}
                      aria-invalid={errors.scopes ? true : undefined}
                    >
                      <div className="flex flex-wrap items-center justify-between gap-2">
                        <legend className="text-small font-medium text-ink">
                          Scopes
                        </legend>
                        <span className="flex gap-1">
                          <Button
                            type="button"
                            variant="ghost"
                            size="sm"
                            onClick={() => field.onChange([...workScopes])}
                          >
                            Select all
                          </Button>
                          <Button
                            type="button"
                            variant="ghost"
                            size="sm"
                            onClick={() => field.onChange([])}
                          >
                            Clear
                          </Button>
                        </span>
                      </div>
                      <p
                        id={`${id}-scopes-help`}
                        className="text-small text-ink-muted"
                      >
                        Write does not include read. Scopes cannot be added
                        later.
                      </p>
                      <div className="grid grid-cols-[1fr_auto_auto] items-center gap-x-4 gap-y-2 rounded-md border border-border p-3">
                        {scopeGroups.map((group) => (
                          <div key={group.service} className="contents">
                            <span className="text-small text-ink">
                              {group.service}
                            </span>
                            {(["read", "write"] as const).map((kind) => {
                              const scope = group[kind];
                              if (!scope) {
                                return <span key={kind} aria-hidden="true" />;
                              }
                              const box = `${id}-${scope}`;
                              return (
                                <span
                                  key={scope}
                                  className="flex items-center gap-2"
                                >
                                  <Checkbox
                                    id={box}
                                    checked={chosen.has(scope)}
                                    onCheckedChange={(on) =>
                                      toggle(scope, on === true)
                                    }
                                    aria-label={`${group.service} ${kind} (${scope})`}
                                  />
                                  <Label
                                    htmlFor={box}
                                    className="text-small font-normal text-ink-muted"
                                  >
                                    {kind === "read" ? "Read" : "Write"}
                                  </Label>
                                </span>
                              );
                            })}
                          </div>
                        ))}
                      </div>
                      <div className="flex items-start gap-2 rounded-md border border-border p-3">
                        <Checkbox
                          id={`${id}-${forwardScope}`}
                          checked={chosen.has(forwardScope)}
                          onCheckedChange={(on) =>
                            toggle(forwardScope, on === true)
                          }
                          aria-describedby={`${id}-forward-help`}
                          className="mt-0.5"
                        />
                        <div className="flex flex-col gap-0.5">
                          <Label
                            htmlFor={`${id}-${forwardScope}`}
                            className="text-small font-medium text-ink"
                          >
                            Forward client addresses ({forwardScope})
                          </Label>
                          <p
                            id={`${id}-forward-help`}
                            className="text-small text-ink-muted"
                          >
                            For a server rendered app such as Next.js: lets the
                            app name each user&apos;s address, so limits and
                            sessions see the user instead of your server. This
                            key can call nothing else, so it holds no other
                            scope.
                          </p>
                        </div>
                      </div>
                      <FieldError id={`${id}-scopes-error`}>
                        {errors.scopes?.message}
                      </FieldError>
                    </fieldset>
                  );
                }}
              />
              <fieldset className="flex flex-col gap-2">
                <legend className="text-small font-medium text-ink">
                  Expires
                </legend>
                <div className="flex flex-col gap-2">
                  {expiryChoices.map((choice) => (
                    <label
                      key={choice.value}
                      className="flex items-center gap-2 text-small text-ink"
                    >
                      <input
                        type="radio"
                        value={choice.value}
                        className="size-4 accent-primary"
                        {...form.register("expiry")}
                      />
                      {choice.label}
                    </label>
                  ))}
                </div>
                {expiry === ("custom" satisfies ExpiryChoice) && (
                  <TextField
                    label="Expiry date"
                    error={errors.customDate}
                    errorId={`${id}-date-error`}
                    help={{
                      id: `${id}-date-help`,
                      text: "The key stops working at the end of this day, in your time zone.",
                    }}
                  >
                    <Input
                      id={`${id}-date`}
                      type="date"
                      min={today()}
                      aria-invalid={errors.customDate ? true : undefined}
                      aria-describedby={`${id}-date-help ${id}-date-error`}
                      aria-required="true"
                      {...form.register("customDate")}
                    />
                  </TextField>
                )}
              </fieldset>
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
                Create key
              </Button>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
}
