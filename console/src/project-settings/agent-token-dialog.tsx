"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Loader2, TriangleAlert } from "lucide-react";
import { useId, useState } from "react";
import { Controller, useForm } from "react-hook-form";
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

import {
  adminScope,
  agentScopes,
  agentTokensKey,
  createAgentToken,
  lifetimeChoices,
  type AgentScope,
} from "./agent-tokens";
import { ApiKeySecret } from "./api-key-secret";
import { scopeGroups } from "./api-keys";

const schema = z.object({
  name: nameSchema,
  scopes: z.array(z.enum(agentScopes)).min(1, "Choose at least one scope."),
  lifetime: z.enum(["3600", "28800", "86400", "604800", "2592000"]),
  dryRunOnly: z.boolean(),
});

type Values = z.infer<typeof schema>;

const defaults: Values = {
  name: "",
  scopes: [],
  lifetime: "28800",
  dryRunOnly: false,
};

const serverFields = {
  name: "name",
  scopes: "scopes",
} as const;

/**
 * "Issue agent token" (spec 0033, AC-22): a name, the sixteen scopes grouped by service with "Select all" and "Clear",
 * `admin` apart with its warning, a lifetime with 8 hours chosen first, and "Dry run only". On `201` the same dialog
 * shows the token once; while it shows, only "Done" closes the dialog, and the token lives in this component's state
 * alone.
 */
export function AgentTokenDialog({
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
  const [token, setToken] = useState<string | null>(null);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: defaults,
  });
  const { errors, isSubmitting } = form.formState;
  const create = useMutation({
    mutationFn: (values: Values) =>
      createAgentToken(project, {
        name: values.name,
        scopes: values.scopes,
        expires_in_seconds: Number(values.lifetime),
        dry_run_only: values.dryRunOnly,
      }),
    gcTime: 0,
  });

  const close = () => {
    form.reset(defaults);
    setMessage(null);
    setToken(null);
    create.reset();
    onOpenChange(false);
  };

  const change = (next: boolean) => {
    // While the token shows, only "Done" closes the dialog.
    if (next || isSubmitting || token !== null) {
      return;
    }
    close();
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const issued = await create.mutateAsync(values);
      await client.invalidateQueries({ queryKey: agentTokensKey(project) });
      setToken(issued.token ?? "");
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "agent_token.limit_reached"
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
        className="max-w-lg"
        showCloseButton={token === null}
        onEscapeKeyDown={(event) => token !== null && event.preventDefault()}
        onInteractOutside={(event) => token !== null && event.preventDefault()}
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <DialogHeader>
          <DialogTitle>
            {token === null ? "Issue agent token" : "Your new agent token"}
          </DialogTitle>
          <DialogDescription>
            {token === null
              ? "A token for a coding agent in this project. It may do only what its scopes and your own role allow, and it expires."
              : "Copy the token now and give it to your agent. Never put it in an app or a web page."}
          </DialogDescription>
        </DialogHeader>
        {token !== null ? (
          <>
            <ApiKeySecret secret={token} label="Agent token" noun="token" />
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
                  placeholder="Claude Code"
                  {...form.register("name")}
                />
              </TextField>
              <Controller
                control={form.control}
                name="scopes"
                render={({ field }) => {
                  const chosen = new Set<AgentScope>(field.value);
                  const toggle = (scope: AgentScope, on: boolean) => {
                    const next = new Set(chosen);
                    if (on) {
                      next.add(scope);
                    } else {
                      next.delete(scope);
                    }
                    field.onChange(agentScopes.filter((s) => next.has(s)));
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
                            onClick={() =>
                              field.onChange(
                                agentScopes.filter(
                                  (s) =>
                                    s !== adminScope || chosen.has(adminScope),
                                ),
                              )
                            }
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
                        Write does not include read. The agent never gets more
                        than your own role allows.
                      </p>
                      <div className="grid grid-cols-[1fr_auto_auto] items-center gap-x-4 gap-y-2 rounded-md border border-border p-3">
                        {scopeGroups.map((group) => (
                          <div key={group.service} className="contents">
                            <span className="text-small text-ink">
                              {group.service}
                            </span>
                            {(["read", "write"] as const).map((kind) => {
                              // Every service scope is an agent scope too.
                              const scope = group[kind] as AgentScope;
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
                          id={`${id}-${adminScope}`}
                          checked={chosen.has(adminScope)}
                          onCheckedChange={(on) =>
                            toggle(adminScope, on === true)
                          }
                          aria-describedby={`${id}-admin-help`}
                          className="mt-0.5"
                        />
                        <div className="flex flex-col gap-0.5">
                          <Label
                            htmlFor={`${id}-${adminScope}`}
                            className="text-small font-medium text-ink"
                          >
                            Admin ({adminScope})
                          </Label>
                          <p
                            id={`${id}-admin-help`}
                            className="flex items-start gap-1 text-small text-ink-muted"
                          >
                            <TriangleAlert
                              aria-hidden="true"
                              className="mt-0.5 size-4 shrink-0 text-warning"
                            />
                            Skips every table permission rule.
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
                  Expires after
                </legend>
                <div className="flex flex-col gap-2">
                  {lifetimeChoices.map((choice) => (
                    <label
                      key={choice.seconds}
                      className="flex items-center gap-2 text-small text-ink"
                    >
                      <input
                        type="radio"
                        value={String(choice.seconds)}
                        className="size-4 accent-primary"
                        {...form.register("lifetime")}
                      />
                      {choice.label}
                    </label>
                  ))}
                </div>
              </fieldset>
              <Controller
                control={form.control}
                name="dryRunOnly"
                render={({ field }) => (
                  <div className="flex items-start gap-2">
                    <Checkbox
                      id={`${id}-dry`}
                      role="switch"
                      checked={field.value}
                      onCheckedChange={(on) => field.onChange(on === true)}
                      aria-describedby={`${id}-dry-help`}
                      className="mt-0.5"
                    />
                    <div className="flex flex-col gap-0.5">
                      <Label
                        htmlFor={`${id}-dry`}
                        className="text-small font-medium text-ink"
                      >
                        Dry run only
                      </Label>
                      <p
                        id={`${id}-dry-help`}
                        className="text-small text-ink-muted"
                      >
                        The agent can preview changes but never make them.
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
                Issue token
              </Button>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
}
