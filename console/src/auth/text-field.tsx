import type { ReactElement } from "react";
import type { FieldError as HookFieldError } from "react-hook-form";

import {
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";

/** A labelled field with its help and its error, tied to the control by id. */
export function TextField({
  label,
  error,
  errorId,
  help,
  children,
}: {
  label: string;
  error: HookFieldError | undefined;
  errorId: string;
  help?: { id: string; text: string };
  children: ReactElement<{ id?: string }>;
}) {
  return (
    <Field data-invalid={error ? true : undefined}>
      <FieldLabel htmlFor={children.props.id}>{label}</FieldLabel>
      {children}
      {help && <FieldDescription id={help.id}>{help.text}</FieldDescription>}
      <FieldError id={errorId}>{error?.message}</FieldError>
    </Field>
  );
}
