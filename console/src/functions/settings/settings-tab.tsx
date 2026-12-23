import { LoadError } from "@/components/states/load-error";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useRouter } from "@/router/navigation";
import { useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { OrvanoApiError } from "orvano";

import type { FunctionInfo } from "@orvano/management";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { TextField } from "@/auth/text-field";
import {
  PrincipalFieldset,
  type KeywordText,
} from "@/components/rules/rules-editor";
import { TypeToConfirm } from "@/components/type-to-confirm";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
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
import { keywordLabels, maxPrincipals } from "@/database/rules";
import { usePaletteAction } from "@/palette/intent";

import {
  FunctionPage,
  focusFunctionHeading,
  type FunctionTabProps,
} from "../function-page";
import {
  deleteFunction,
  functionInfoKey,
  functionKey,
  functionsKey,
  runtimeName,
  updateFunction,
  useRuntimes,
} from "../functions";
import { invokeKeywords, invokeSummary } from "../invoke-rule";
import { ProblemAlert } from "../problem-alert";
import { functionsHref } from "../routes";
import {
  limitChanges,
  limitFields,
  limitsSchema,
  limitValues,
  type LimitValues,
} from "./limits";

/** The Settings tab (spec 0068, AC-11): runtime, limits, who may call, and delete. */
export function SettingsTab() {
  return (
    <FunctionPage readOnlyNote="You can read this function's settings. Developers and admins change them.">
      {(props) => (
        <div className="flex max-w-3xl flex-col gap-8">
          {/* Not keyed by the saved values: a remount after a save would drop the status line and the focus. */}
          <RuntimeForm {...props} />
          <LimitsForm {...props} />
          <InvokeForm {...props} />
          {props.canChange && <DeleteFunction {...props} />}
        </div>
      )}
    </FunctionPage>
  );
}

/** Puts a saved function in the cache and refreshes the list. */
function useSaved(project: string, name: string) {
  const client = useQueryClient();
  return (next: FunctionInfo) => {
    client.setQueryData(functionInfoKey(project, name), next);
    void client.invalidateQueries({ queryKey: functionsKey(project) });
  };
}

function Section({
  id,
  title,
  description,
  children,
}: {
  id: string;
  title: string;
  description: string;
  children: React.ReactNode;
}) {
  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-4 rounded-lg border border-border bg-surface p-5"
    >
      <div className="flex flex-col gap-1">
        <h2 id={`${id}-title`} className="text-h2 text-ink">
          {title}
        </h2>
        <p className="text-small text-ink-muted">{description}</p>
      </div>
      {children}
    </section>
  );
}

function RuntimeForm({ project, fn, canChange }: FunctionTabProps) {
  const id = useId();
  const runtimes = useRuntimes(project);
  const saved = useSaved(project, fn.name);
  const [runtime, setRuntime] = useState(fn.runtime);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [status, setStatus] = useState("");

  const save = async () => {
    setBusy(true);
    setError(null);
    setStatus("");
    try {
      const next = await updateFunction(project, fn.name, { runtime });
      saved(next);
      setRuntime(next.runtime);
      setStatus("Runtime saved. The next build uses it.");
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Section
      id={id}
      title="Runtime"
      description="The language and version the function builds and runs on. The next build uses a change; deployments already built keep theirs."
    >
      {canChange ? (
        <form
          className="flex flex-wrap items-end gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            void save();
          }}
        >
          <Field className="w-72">
            <FieldLabel htmlFor={`${id}-runtime`}>Runtime</FieldLabel>
            <Select
              value={runtimes.data ? runtime : ""}
              onValueChange={setRuntime}
              disabled={busy || !runtimes.data}
            >
              <SelectTrigger id={`${id}-runtime`}>
                <SelectValue placeholder={fn.runtime} />
              </SelectTrigger>
              <SelectContent>
                {(runtimes.data?.items ?? []).map((r) => (
                  <SelectItem key={r.id} value={r.id}>
                    {r.name}
                  </SelectItem>
                ))}
                {runtimes.data &&
                  !runtimes.data.items.some((r) => r.id === fn.runtime) && (
                    <SelectItem value={fn.runtime}>{fn.runtime}</SelectItem>
                  )}
              </SelectContent>
            </Select>
          </Field>
          <Button type="submit" disabled={busy || runtime === fn.runtime}>
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            Save runtime
          </Button>
        </form>
      ) : (
        <p className="text-body text-ink">
          {runtimeName(runtimes.data?.items, fn.runtime)}
        </p>
      )}
      {canChange && runtimes.isError && (
        <LoadError
          compact
          error={runtimes.error}
          retry={() => void runtimes.refetch()}
        />
      )}
      <p role="status" className="text-small text-ink empty:hidden">
        {status}
      </p>
      <ProblemAlert error={error} />
    </Section>
  );
}

function LimitsForm({ project, fn, canChange }: FunctionTabProps) {
  const id = useId();
  const saved = useSaved(project, fn.name);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [status, setStatus] = useState("");
  const form = useForm<LimitValues>({
    resolver: zodResolver(limitsSchema),
    defaultValues: limitValues(fn),
    mode: "onChange",
  });
  const { errors, isSubmitting } = form.formState;
  const watched = useWatch({ control: form.control }) as LimitValues;
  const changes = limitsSchema.safeParse(watched).success
    ? limitChanges(fn, watched)
    : { invalid: true };
  const dirty = Object.keys(changes).length > 0;

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setStatus("");
    const body = limitChanges(fn, values);
    if (Object.keys(body).length === 0) {
      return;
    }
    try {
      const next = await updateFunction(project, fn.name, body);
      saved(next);
      form.reset(limitValues(next));
      setStatus("Limits saved. The next call uses them.");
    } catch (error) {
      setMessage(applyProblem(form, error, limitFields));
    }
  });

  const field = (
    name: keyof LimitValues,
    label: string,
    help: string,
    unit: string,
  ) => (
    <TextField
      label={label}
      error={errors[name]}
      errorId={`${id}-${name}-error`}
      help={{ id: `${id}-${name}-help`, text: help }}
    >
      <Input
        id={`${id}-${name}`}
        inputMode="decimal"
        autoComplete="off"
        readOnly={!canChange}
        aria-invalid={errors[name] ? true : undefined}
        aria-describedby={`${id}-${name}-help ${id}-${name}-error`}
        aria-label={`${label} in ${unit}`}
        className="w-40 tabular-nums"
        {...form.register(name)}
      />
    </TextField>
  );

  return (
    <Section
      id={id}
      title="Limits"
      description="How long one call may run, how much memory it gets, and how many calls run at once. The next call uses a change."
    >
      <form noValidate onSubmit={submit} className="flex flex-col gap-4">
        <FieldGroup className="grid gap-4 sm:grid-cols-3">
          {field("timeout", "Timeout", "Seconds, 1 to 300.", "seconds")}
          {field("memory", "Memory", "MB, 128 to 1,024.", "MB")}
          {field(
            "concurrency",
            "Concurrency",
            "Calls at once, 1 to 10.",
            "calls",
          )}
        </FieldGroup>
        <FormAlert message={message} />
        {canChange && (
          <Button
            type="submit"
            variant="secondary"
            className="self-start"
            disabled={isSubmitting || !dirty}
          >
            {isSubmitting && (
              <Loader2 aria-hidden="true" className="animate-spin" />
            )}
            Save limits
          </Button>
        )}
        <p role="status" className="text-small text-ink empty:hidden">
          {status}
        </p>
      </form>
    </Section>
  );
}

/** The invoke rule's keyword text: the checkbox labels for a function's callers (spec 0062, AC-3). */
const invokeText: KeywordText = {
  ...keywordLabels,
  any: { label: "Anyone", help: "Every caller, signed in or not." },
  guests: {
    label: "Signed out visitors",
    help: "Callers with no app user, such as a public webhook sender.",
  },
  users: {
    label: "Signed in users",
    help: "Any signed in app user. This is as open as your sign up is.",
  },
};

function sameList(a: readonly string[], b: readonly string[]) {
  const x = [...a].sort();
  const y = [...b].sort();
  return x.length === y.length && x.every((v, i) => v === y[i]);
}

function InvokeForm({ project, fn, canChange }: FunctionTabProps) {
  const id = useId();
  const saved = useSaved(project, fn.name);
  const [draft, setDraft] = useState<string[]>([...fn.invoke]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [fieldError, setFieldError] = useState<string | undefined>();
  const [status, setStatus] = useState("");
  const dirty = !sameList(draft, fn.invoke);

  const save = async () => {
    setError(null);
    setStatus("");
    if (draft.length > maxPrincipals) {
      setFieldError(`A list holds at most ${maxPrincipals} entries.`);
      document.getElementById(`${id}-invoke`)?.focus();
      return;
    }
    setFieldError(undefined);
    setBusy(true);
    try {
      const next = await updateFunction(project, fn.name, { invoke: draft });
      saved(next);
      setDraft([...next.invoke]);
      setStatus(`Saved. Who may call: ${invokeSummary(next.invoke)}.`);
    } catch (failure) {
      if (
        failure instanceof OrvanoApiError &&
        failure.code === "request.validation_failed" &&
        failure.errors.length > 0
      ) {
        setFieldError(failure.errors[0].detail);
      } else {
        setError(failure);
      }
    } finally {
      setBusy(false);
    }
  };

  return (
    <Section
      id={id}
      title="Who may call"
      description="Who may call the function over HTTP or from an app. Server keys, triggers, other functions and the console always may. An empty list lets only them call."
    >
      <p className="text-body text-ink">
        Now: <span className="font-medium">{invokeSummary(fn.invoke)}</span>
      </p>
      <PrincipalFieldset
        id={`${id}-invoke`}
        label="Callers"
        list={draft}
        error={fieldError}
        disabled={!canChange || busy}
        keywords={invokeKeywords}
        keywordText={invokeText}
        onChange={(next) => {
          setDraft(next);
          setStatus("");
        }}
      />
      {canChange && (
        <div className="flex gap-2">
          <Button
            variant="secondary"
            disabled={busy || !dirty}
            onClick={() => void save()}
          >
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            Save who may call
          </Button>
          <Button
            variant="secondary"
            disabled={busy || !dirty}
            onClick={() => setDraft([...fn.invoke])}
          >
            Reset
          </Button>
        </div>
      )}
      <p role="status" className="text-small text-ink empty:hidden">
        {status}
      </p>
      <ProblemAlert error={error} />
    </Section>
  );
}

function DeleteFunction({ project, fn }: FunctionTabProps) {
  const id = useId();
  const router = useRouter();
  const client = useQueryClient();
  const [open, setOpen] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [left, setLeft] = useState(false);
  const opener = useRef<HTMLButtonElement>(null);
  // The command palette's Delete function opens this same confirm (spec 0088).
  usePaletteAction("functions.delete", () => setOpen(true), {
    enabled: true,
    target: fn.name,
  });

  const confirm = async () => {
    setError(null);
    setDeleting(true);
    try {
      await deleteFunction(project, fn.name);
    } catch (failure) {
      // Deleted by someone else meanwhile counts as deleted.
      if (!(
        failure instanceof OrvanoApiError &&
        failure.code === "function.not_found"
      )) {
        setDeleting(false);
        setError(failure);
        return;
      }
    }
    setLeft(true);
    setOpen(false);
    client.removeQueries({ queryKey: functionKey(project, fn.name) });
    await client.invalidateQueries({ queryKey: functionsKey(project) });
    router.push(
      `${functionsHref(project)}&deleted=${encodeURIComponent(fn.name)}`,
    );
  };

  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-3 rounded-lg border border-danger p-5"
    >
      <h2 id={`${id}-title`} className="text-h2 text-ink">
        Delete function
      </h2>
      <p className="text-small text-ink-muted">
        Deletes the function with every deployment, build, log, run, trigger and
        its GitHub link. Its address stops answering at once.
      </p>
      <Button
        ref={opener}
        variant="destructive"
        className="self-start"
        onClick={() => setOpen(true)}
      >
        Delete function
      </Button>
      <Dialog open={open} onOpenChange={(next) => !deleting && setOpen(next)}>
        <DialogContent
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            if (!left) {
              if (opener.current) {
                opener.current.focus();
              } else {
                focusFunctionHeading();
              }
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>Delete {fn.name}?</DialogTitle>
            <DialogDescription>
              Everything the function holds is deleted and its address stops
              answering. This cannot be undone.
            </DialogDescription>
          </DialogHeader>
          <TypeToConfirm
            resourceName={fn.name}
            actionLabel={deleting ? "Deleting…" : "Delete"}
            onConfirm={() => void confirm()}
          >
            <ProblemAlert error={error} />
          </TypeToConfirm>
        </DialogContent>
      </Dialog>
    </section>
  );
}
