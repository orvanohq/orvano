import { LoadError } from "@/components/states/load-error";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useRouter } from "@/router/navigation";
import { useEffect, useId, useState, type RefObject } from "react";
import { Controller, useForm } from "react-hook-form";
import { OrvanoApiError } from "orvano";
import { z } from "zod";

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
import {
  Field,
  FieldError,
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
import { functionsNav } from "@/shell/nav";

import {
  createFunction,
  functionNamePattern,
  functionsKey,
  useRuntimes,
} from "./functions";
import { functionHref } from "./routes";

const schema = z.object({
  name: z
    .string()
    .trim()
    .min(1, "Enter a name.")
    .max(63, "Use at most 63 characters.")
    .regex(
      functionNamePattern,
      "Use lowercase letters, digits and -, starting and ending with a letter or digit.",
    ),
  runtime: z.string().min(1, "Pick a runtime."),
});

type Values = z.infer<typeof schema>;

const empty: Values = { name: "", runtime: "" };

/**
 * New function (spec 0068, AC-2): a name and a runtime; the limits and the invoke rule keep the server's defaults. On
 * success the new function's Deployments tab opens.
 */
export function NewFunctionDialog({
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
  const runtimes = useRuntimes(project);
  const [navigated, setNavigated] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: empty,
    mode: "onChange",
  });
  const { errors, isSubmitting } = form.formState;
  const first = runtimes.data?.items[0]?.id;

  useEffect(() => {
    if (open && first && !form.getValues("runtime")) {
      form.setValue("runtime", first);
    }
  }, [open, first, form]);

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
      const fn = await createFunction(project, {
        name: values.name,
        runtime: values.runtime,
      });
      await client.invalidateQueries({ queryKey: functionsKey(project) });
      form.reset(empty);
      setNavigated(true);
      onOpenChange(false);
      router.push(
        functionHref(functionsNav.deployments.route, project, fn.name),
      );
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "function.name_taken"
      ) {
        form.setError("name", {
          type: "server",
          message: "This project already has a function with this name.",
        });
        form.setFocus("name");
        return;
      }
      setMessage(
        applyProblem(form, error, { name: "name", runtime: "runtime" }),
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
          <DialogTitle>New function</DialogTitle>
          <DialogDescription>
            A function runs your code on Orvano. It has no code until you deploy
            it.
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
                text: "Lowercase letters, digits and -. It is part of the function's address and never changes.",
              }}
            >
              <Input
                id={`${id}-name`}
                aria-invalid={errors.name ? true : undefined}
                aria-describedby={`${id}-name-help ${id}-name-error`}
                aria-required="true"
                autoComplete="off"
                spellCheck={false}
                placeholder="send-welcome"
                className="font-mono"
                {...form.register("name")}
              />
            </TextField>
            <Controller
              control={form.control}
              name="runtime"
              render={({ field }) => (
                <Field data-invalid={errors.runtime ? true : undefined}>
                  <FieldLabel htmlFor={`${id}-runtime`}>Runtime</FieldLabel>
                  <Select
                    value={field.value}
                    onValueChange={field.onChange}
                    disabled={isSubmitting || !runtimes.data}
                  >
                    <SelectTrigger
                      id={`${id}-runtime`}
                      ref={field.ref}
                      aria-describedby={`${id}-runtime-error`}
                      aria-invalid={errors.runtime ? true : undefined}
                    >
                      <SelectValue
                        placeholder={
                          runtimes.isError
                            ? "The runtimes could not be loaded"
                            : "Loading runtimes…"
                        }
                      />
                    </SelectTrigger>
                    <SelectContent>
                      {runtimes.data?.items.map((runtime) => (
                        <SelectItem key={runtime.id} value={runtime.id}>
                          {runtime.name}
                        </SelectItem>
                      ))}
                    </SelectContent>
                  </Select>
                  {runtimes.isError && (
                    <LoadError
                      compact
                      error={runtimes.error}
                      retry={() => void runtimes.refetch()}
                    />
                  )}
                  <FieldError id={`${id}-runtime-error`}>
                    {errors.runtime?.message}
                  </FieldError>
                </Field>
              )}
            />
          </FieldGroup>
          <p className="text-small text-ink-muted">
            Only server keys and the console may call it until you change who
            may call it in Settings.
          </p>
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
              Create function
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
