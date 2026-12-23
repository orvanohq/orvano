import { announce } from "@/palette/store";
import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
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
import { nameSchema } from "@/projects/projects";

import {
  AgentScopeFieldset,
  DryRunField,
  LifetimeFieldset,
} from "./agent-token-fields";
import { agentScopes, agentTokensKey, createAgentToken } from "./agent-tokens";
import { ApiKeySecret } from "@/project-settings/api-key-secret";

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
      announce("Agent token issued.");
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
        size="lg"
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
                render={({ field }) => (
                  <AgentScopeFieldset
                    id={id}
                    value={field.value}
                    onChange={field.onChange}
                    error={errors.scopes?.message}
                  />
                )}
              />
              <LifetimeFieldset register={form.register("lifetime")} />
              <Controller
                control={form.control}
                name="dryRunOnly"
                render={({ field }) => (
                  <DryRunField
                    id={id}
                    checked={field.value}
                    onChange={field.onChange}
                  />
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
