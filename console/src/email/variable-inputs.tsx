"use client";

import { useId, type ReactNode } from "react";

import {
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";

import { builtInHelp } from "./variables";

/**
 * One input per custom variable (spec 0056, AC-20): sample values in the editor, the send's values in compose. The
 * label is the variable as written, `{{order_id}}`.
 */
export function VariableInputs({
  legend,
  help,
  names,
  values,
  errors,
  required,
  readOnly,
  onChange,
}: {
  legend: string;
  help: ReactNode;
  names: readonly string[];
  values: Record<string, string>;
  errors?: Record<string, string>;
  required: boolean;
  readOnly?: boolean;
  onChange: (name: string, value: string) => void;
}) {
  const id = useId();
  if (names.length === 0) {
    return null;
  }
  return (
    <fieldset className="flex flex-col gap-3">
      <legend className="mb-1 text-small font-semibold text-ink">
        {legend}
      </legend>
      <p className="text-small text-ink-muted">{help}</p>
      {names.map((name) => {
        const error = errors?.[name];
        const inputId = `${id}-${name}`;
        return (
          <Field key={name} data-invalid={error ? true : undefined}>
            <FieldLabel htmlFor={inputId} className="font-mono">
              {`{{${name}}}`}
            </FieldLabel>
            <Input
              id={inputId}
              data-variable={name}
              value={values[name] ?? ""}
              readOnly={readOnly}
              aria-required={required ? "true" : undefined}
              aria-invalid={error ? true : undefined}
              aria-describedby={`${inputId}-error`}
              autoComplete="off"
              onChange={(event) => onChange(name, event.target.value)}
            />
            <FieldError id={`${inputId}-error`}>{error}</FieldError>
          </Field>
        );
      })}
    </fieldset>
  );
}

/** The built in variables, each as written with what it becomes. */
export function BuiltInList({
  names,
  labelledBy,
}: {
  names: readonly string[];
  labelledBy: string;
}) {
  return (
    <ul
      aria-labelledby={labelledBy}
      className="flex flex-col gap-1 text-small text-ink-muted"
    >
      {names.map((name) => (
        <li key={name}>
          <code className="rounded-sm bg-surface-subtle px-1.5 py-0.5 font-mono text-mono-small text-ink">
            {`{{${name}}}`}
          </code>{" "}
          {builtInHelp[name]}
        </li>
      ))}
    </ul>
  );
}

/** The `{{ … }}` that are not variables, as a warning: the server leaves them as written. */
export function NotVariablesWarning({ found }: { found: readonly string[] }) {
  if (found.length === 0) {
    return null;
  }
  return (
    <FieldDescription className="rounded-md border border-warning bg-warning-subtle p-2 text-ink">
      Not a variable, so it stays as written:{" "}
      {found.map((text, i) => (
        <span key={text}>
          {i > 0 && ", "}
          <code className="font-mono text-mono-small">{text}</code>
        </span>
      ))}
      . A variable name uses only a to z and _.
    </FieldDescription>
  );
}
