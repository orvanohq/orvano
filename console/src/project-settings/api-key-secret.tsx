"use client";

import { Check, Copy, TriangleAlert } from "lucide-react";
import { useId, useState } from "react";

import { Button } from "@/components/ui/button";
import { Field, FieldDescription, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";

/**
 * The secret of a new key (spec 0013, AC-19): shown once in a read only field with "Copy" and a warning. It lives in
 * the dialog's state only; nothing writes it to the query cache or to browser storage.
 */
export function ApiKeySecret({
  secret,
  label = "Secret key",
  noun = "key",
}: {
  secret: string;
  /** The field's label; an agent token says "Agent token" (spec 0033). */
  label?: string;
  /** What the secret is, in the warning and the copied notice. */
  noun?: string;
}) {
  const id = useId();
  const [copied, setCopied] = useState(false);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(secret);
      setCopied(true);
    } catch {
      // Some browsers refuse the clipboard; the field stays selectable.
      document.getElementById(`${id}-secret`)?.focus();
    }
  };

  return (
    <div className="flex flex-col gap-3">
      <Field>
        <FieldLabel htmlFor={`${id}-secret`}>{label}</FieldLabel>
        <div className="flex gap-2">
          <Input
            id={`${id}-secret`}
            readOnly
            value={secret}
            aria-describedby={`${id}-warning`}
            spellCheck={false}
            autoComplete="off"
            className="font-mono text-mono-small"
            onFocus={(event) => event.currentTarget.select()}
          />
          <Button type="button" variant="secondary" onClick={() => void copy()}>
            {copied ? (
              <Check aria-hidden="true" />
            ) : (
              <Copy aria-hidden="true" />
            )}
            {copied ? "Copied" : "Copy"}
          </Button>
        </div>
        <FieldDescription id={`${id}-warning`}>
          <span className="flex items-start gap-2 text-ink">
            <TriangleAlert
              aria-hidden="true"
              className="mt-0.5 size-4 shrink-0 text-warning"
            />
            This is the only time this {noun} is shown. Store it somewhere safe.
          </span>
        </FieldDescription>
      </Field>
      <p role="status" aria-live="polite" className="sr-only">
        {copied ? `The ${noun} was copied.` : ""}
      </p>
    </div>
  );
}
