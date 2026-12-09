"use client";

import { useId } from "react";

import { Field, FieldDescription, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";

/** Whether every name was typed exactly (spec 0034, AC-10: case and spaces matter). */
export function allTyped(
  names: readonly string[],
  typed: readonly string[],
): boolean {
  return names.every((name, i) => typed[i] === name);
}

/**
 * One "Type <name> to confirm" field per name a destructive plan lists in `confirm` (spec 0034, AC-10). The danger
 * button lives in the review dialog's footer and enables when {@link allTyped} holds.
 */
export function ConfirmNames({
  names,
  typed,
  onChange,
  disabled,
}: {
  names: readonly string[];
  typed: readonly string[];
  onChange: (typed: string[]) => void;
  disabled?: boolean;
}) {
  const id = useId();
  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-3 rounded-md border border-danger bg-danger-subtle p-3"
    >
      <h3 id={`${id}-title`} className="text-body-strong text-ink">
        This drops data
      </h3>
      <p className="text-small text-ink">
        Every value in what is dropped is gone once this applies. Type each name
        to confirm.
      </p>
      {names.map((name, index) => (
        <Field key={name}>
          <FieldLabel htmlFor={`${id}-${index}`}>
            Type <span className="font-mono text-mono">{name}</span> to confirm
          </FieldLabel>
          <Input
            id={`${id}-${index}`}
            value={typed[index] ?? ""}
            disabled={disabled}
            autoComplete="off"
            spellCheck={false}
            className="bg-background font-mono"
            aria-describedby={`${id}-help`}
            onChange={(event) => {
              const next = names.map((_, i) => typed[i] ?? "");
              next[index] = event.target.value;
              onChange(next);
            }}
          />
        </Field>
      ))}
      <FieldDescription id={`${id}-help`} className="text-ink">
        This can&apos;t be undone.
      </FieldDescription>
    </section>
  );
}
