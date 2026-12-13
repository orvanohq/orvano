"use client";

import { Plus, Send, Trash2, X } from "lucide-react";
import { useId, useRef, useState } from "react";
import { OrvanoApiError } from "orvano";

import type { FunctionCallResult } from "@orvano/management";

import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Field, FieldError, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { longCalls } from "@/lib/api/transport";

import { FunctionPage, type FunctionTabProps } from "../function-page";
import { inProject } from "../functions";
import { problemText } from "../problems";
import { InvokeAnswer } from "./answer";
import {
  checkInvoke,
  invokeBody,
  invokeCaps,
  invokeMethods,
  isClean,
  type InvokeErrors,
  type InvokeForm,
} from "./request";

/** The Invoke tab (spec 0068, AC-12): a test call for developers and admins; a viewer gets a note. */
export function InvokeTab() {
  return (
    <FunctionPage readOnlyNote="Calling a function from the console needs the developer role.">
      {(props) => (props.canChange ? <Invoke {...props} /> : null)}
    </FunctionPage>
  );
}

const startForm: InvokeForm = {
  method: "POST",
  path: "/",
  query: "",
  headers: [],
  body: "",
  base64: false,
};

type Outcome =
  | { kind: "answer"; result: FunctionCallResult }
  | { kind: "problem"; error: unknown }
  | { kind: "canceled" };

function Invoke({ project, fn }: FunctionTabProps) {
  const id = useId();
  // Form and answer live in this state only (AC-12): nothing reaches the query cache, the address or storage.
  const [form, setForm] = useState<InvokeForm>(startForm);
  const [errors, setErrors] = useState<InvokeErrors>({});
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  const [sending, setSending] = useState(false);
  const [status, setStatus] = useState("");
  const controller = useRef<AbortController | null>(null);
  const nextKey = useRef(1);
  const result = useRef<HTMLDivElement>(null);

  const set = (next: Partial<InvokeForm>) =>
    setForm((f) => ({ ...f, ...next }));

  const send = async () => {
    const found = checkInvoke(form);
    setErrors(found);
    if (!isClean(found)) {
      setStatus("Fix the marked fields, then send again.");
      return;
    }
    const abort = new AbortController();
    controller.current = abort;
    setSending(true);
    setOutcome(null);
    setStatus(`Calling ${fn.name}…`);
    try {
      const answer = await longCalls.function.testInvoke(
        fn.name,
        invokeBody(form),
        inProject(project, abort.signal),
      );
      setOutcome({ kind: "answer", result: answer });
      setStatus(
        answer.status === null
          ? `${fn.name} answered with no status.`
          : `${fn.name} answered ${answer.status}.`,
      );
    } catch (error) {
      if (abort.signal.aborted) {
        setOutcome({ kind: "canceled" });
        setStatus("The call was canceled.");
      } else {
        setOutcome({ kind: "problem", error });
        setStatus("The call failed.");
      }
    } finally {
      controller.current = null;
      setSending(false);
      result.current?.focus();
    }
  };

  const headerError = (key: number) => errors.rows?.[key];

  return (
    <div className="flex max-w-4xl flex-col gap-6">
      <form
        noValidate
        aria-labelledby={`${id}-title`}
        className="flex flex-col gap-4"
        onSubmit={(event) => {
          event.preventDefault();
          void send();
        }}
      >
        <div className="flex flex-col gap-1">
          <h2 id={`${id}-title`} className="text-h2 text-ink">
            Test call
          </h2>
          <p className="max-w-prose text-small text-ink-muted">
            Calls {fn.name}&apos;s active deployment as you, and records a run.
            Orvano removes <code className="font-mono">Authorization</code>,{" "}
            <code className="font-mono">Cookie</code>, every{" "}
            <code className="font-mono">Orvano-*</code> header and the proxy and
            hop by hop headers (<code className="font-mono">Host</code>,{" "}
            <code className="font-mono">Forwarded</code>,{" "}
            <code className="font-mono">X-Forwarded-*</code> and the like)
            before the function sees the request.
          </p>
        </div>
        <div className="flex flex-wrap items-start gap-4">
          <Field className="w-36">
            <FieldLabel htmlFor={`${id}-method`}>Method</FieldLabel>
            <Select
              value={form.method}
              onValueChange={(method) => set({ method })}
              disabled={sending}
            >
              <SelectTrigger id={`${id}-method`} className="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                {invokeMethods.map((method) => (
                  <SelectItem key={method} value={method}>
                    {method}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          </Field>
          <Field
            className="min-w-48 flex-1"
            data-invalid={errors.path ? true : undefined}
          >
            <FieldLabel htmlFor={`${id}-path`}>Path</FieldLabel>
            <Input
              id={`${id}-path`}
              value={form.path}
              disabled={sending}
              autoComplete="off"
              spellCheck={false}
              className="font-mono"
              aria-invalid={errors.path ? true : undefined}
              aria-describedby={`${id}-path-error`}
              onChange={(event) => set({ path: event.target.value })}
            />
            <FieldError id={`${id}-path-error`}>{errors.path}</FieldError>
          </Field>
        </div>
        <Field data-invalid={errors.query ? true : undefined}>
          <FieldLabel htmlFor={`${id}-query`}>Query</FieldLabel>
          <Input
            id={`${id}-query`}
            value={form.query}
            disabled={sending}
            autoComplete="off"
            spellCheck={false}
            placeholder="name=value&other=value"
            className="font-mono"
            aria-invalid={errors.query ? true : undefined}
            aria-describedby={`${id}-query-error`}
            onChange={(event) => set({ query: event.target.value })}
          />
          <FieldError id={`${id}-query-error`}>{errors.query}</FieldError>
        </Field>
        <fieldset className="flex flex-col gap-2">
          <legend className="mb-2 text-body-strong text-ink">Headers</legend>
          {form.headers.length === 0 && (
            <p className="text-small text-ink-muted">No headers.</p>
          )}
          {form.headers.map((row, index) => (
            <div key={row.key} className="flex flex-wrap items-start gap-2">
              <Field
                className="min-w-40 flex-1"
                data-invalid={headerError(row.key)?.name ? true : undefined}
              >
                <FieldLabel
                  htmlFor={`${id}-h${row.key}-name`}
                  className="sr-only"
                >
                  Header {index + 1} name
                </FieldLabel>
                <Input
                  id={`${id}-h${row.key}-name`}
                  value={row.name}
                  placeholder="Name"
                  disabled={sending}
                  autoComplete="off"
                  spellCheck={false}
                  className="font-mono"
                  aria-invalid={headerError(row.key)?.name ? true : undefined}
                  aria-describedby={`${id}-h${row.key}-name-error`}
                  onChange={(event) =>
                    set({
                      headers: form.headers.map((h) =>
                        h.key === row.key
                          ? { ...h, name: event.target.value }
                          : h,
                      ),
                    })
                  }
                />
                <FieldError id={`${id}-h${row.key}-name-error`}>
                  {headerError(row.key)?.name}
                </FieldError>
              </Field>
              <Field
                className="min-w-48 flex-[2]"
                data-invalid={headerError(row.key)?.value ? true : undefined}
              >
                <FieldLabel
                  htmlFor={`${id}-h${row.key}-value`}
                  className="sr-only"
                >
                  Header {index + 1} value
                </FieldLabel>
                <Input
                  id={`${id}-h${row.key}-value`}
                  value={row.value}
                  placeholder="Value"
                  disabled={sending}
                  autoComplete="off"
                  spellCheck={false}
                  className="font-mono"
                  aria-invalid={headerError(row.key)?.value ? true : undefined}
                  aria-describedby={`${id}-h${row.key}-value-error`}
                  onChange={(event) =>
                    set({
                      headers: form.headers.map((h) =>
                        h.key === row.key
                          ? { ...h, value: event.target.value }
                          : h,
                      ),
                    })
                  }
                />
                <FieldError id={`${id}-h${row.key}-value-error`}>
                  {headerError(row.key)?.value}
                </FieldError>
              </Field>
              <Button
                type="button"
                variant="ghost"
                size="icon"
                disabled={sending}
                aria-label={`Remove header ${index + 1}${row.name ? ` (${row.name})` : ""}`}
                onClick={() =>
                  set({
                    headers: form.headers.filter((h) => h.key !== row.key),
                  })
                }
              >
                <Trash2 aria-hidden="true" />
              </Button>
            </div>
          ))}
          <FieldError>{errors.headers}</FieldError>
          <Button
            type="button"
            variant="secondary"
            size="sm"
            className="self-start"
            disabled={sending || form.headers.length >= invokeCaps.headerCount}
            onClick={() => {
              const key = nextKey.current++;
              set({ headers: [...form.headers, { key, name: "", value: "" }] });
              requestAnimationFrame(() =>
                document.getElementById(`${id}-h${key}-name`)?.focus(),
              );
            }}
          >
            <Plus aria-hidden="true" data-icon="inline-start" />
            Add header
          </Button>
        </fieldset>
        <Field data-invalid={errors.body ? true : undefined}>
          <FieldLabel htmlFor={`${id}-body`}>Body</FieldLabel>
          <Textarea
            id={`${id}-body`}
            value={form.body}
            disabled={sending}
            rows={8}
            spellCheck={false}
            className="font-mono"
            aria-invalid={errors.body ? true : undefined}
            aria-describedby={`${id}-body-error`}
            onChange={(event) => set({ body: event.target.value })}
          />
          <FieldError id={`${id}-body-error`}>{errors.body}</FieldError>
        </Field>
        <div className="flex items-center gap-2">
          <Checkbox
            id={`${id}-base64`}
            checked={form.base64}
            disabled={sending}
            onCheckedChange={(next) => set({ base64: next === true })}
          />
          <FieldLabel htmlFor={`${id}-base64`}>Body is base64</FieldLabel>
        </div>
        <div className="flex items-center gap-3">
          <Button type="submit" disabled={sending}>
            <Send aria-hidden="true" data-icon="inline-start" />
            {sending ? "Sending…" : "Send"}
          </Button>
          {sending && (
            <Button
              type="button"
              variant="secondary"
              onClick={() => controller.current?.abort()}
            >
              <X aria-hidden="true" data-icon="inline-start" />
              Cancel
            </Button>
          )}
          <p role="status" className="text-small text-ink">
            {status}
          </p>
        </div>
      </form>
      <div ref={result} tabIndex={-1} className="outline-none">
        {outcome?.kind === "answer" && (
          <InvokeAnswer
            project={project}
            name={fn.name}
            result={outcome.result}
          />
        )}
        {outcome?.kind === "problem" && <CallProblem error={outcome.error} />}
      </div>
    </div>
  );
}

/** A problem answer: its code, `detail` and `hint`; no run link, the SDK error carries no run ID (AC-12). */
function CallProblem({ error }: { error: unknown }) {
  const { title, body } = problemText(error);
  return (
    <div
      role="alert"
      className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-body text-ink"
    >
      {error instanceof OrvanoApiError && (
        <p className="font-mono text-mono-small">
          {error.status} {error.code}
        </p>
      )}
      <p className="font-semibold">{title}</p>
      {body && <p>{body}</p>}
    </div>
  );
}
