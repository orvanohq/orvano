"use client";

import { Loader2 } from "lucide-react";
import { useSyncExternalStore, type ReactNode } from "react";
import type { FieldValues, Path, UseFormReturn } from "react-hook-form";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import { Button } from "@/components/ui/button";
import { waitInWords } from "@/lib/api/client";

/** A form level message: shown in an alert above the button. */
export type FormMessage = { title: string; body: ReactNode };

/**
 * Puts a failed call on the form: each bad field of a validation problem on its field (by the server's snake_case
 * name), then focus on the first; anything else as a form level message. Answers the message, or `null` when the
 * problem was all field errors.
 */
export function applyProblem<T extends FieldValues>(
  form: UseFormReturn<T>,
  error: unknown,
  fields: Record<string, Path<T>>,
  explain: (problem: OrvanoApiError) => FormMessage | null = () => null,
): FormMessage | null {
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }

  if (!(error instanceof OrvanoApiError)) {
    return {
      title: "Something went wrong",
      body: "Try again. If it keeps failing, check the Orvano logs.",
    };
  }

  const known = error.errors.filter((e) => fields[e.field] !== undefined);
  if (
    error.code === "request.validation_failed" &&
    known.length === error.errors.length &&
    known.length > 0
  ) {
    for (const e of known) {
      form.setError(fields[e.field], { type: "server", message: e.detail });
    }
    form.setFocus(fields[known[0].field]);
    return null;
  }

  const explained = explain(error);
  if (explained) {
    return explained;
  }

  if (error.status === 429) {
    const wait = error.retryAfter;
    return {
      title: "Too many attempts",
      body: wait ? `Wait ${waitInWords(wait)}, then try again.` : error.detail,
    };
  }

  return { title: error.detail, body: error.hint };
}

/**
 * The `fields` map of {@link applyProblem} for the fields a problem names, through `resolve`: for a server that names
 * an item (`labels[3]`, `native_client_ids.0`) where the form has one field for the whole list.
 */
export function fieldsOf<T extends FieldValues>(
  error: unknown,
  resolve: (field: string) => Path<T> | undefined,
): Record<string, Path<T>> {
  const fields: Record<string, Path<T>> = {};
  if (error instanceof OrvanoApiError) {
    for (const e of error.errors) {
      const path = resolve(e.field);
      if (path !== undefined) {
        fields[e.field] = path;
      }
    }
  }
  return fields;
}

/** A field name without its item index: `labels[3]` and `labels.3` read as `labels`. */
export function baseField(field: string): string {
  return field.replace(/(\[\d+\]|\.\d+)+$/, "");
}

/** The form level alert: announced at once, with the problem's title and what to do. */
export function FormAlert({ message }: { message: FormMessage | null }) {
  return (
    <div role="alert" aria-live="assertive" className="empty:sr-only">
      {message && (
        <div className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
          <p className="font-semibold">{message.title}</p>
          <div>{message.body}</div>
        </div>
      )}
    </div>
  );
}

/** The one primary button of an entry form, disabled with a spinner while the form sends. */
export function SubmitButton({
  busy,
  children,
  busyLabel,
}: {
  busy: boolean;
  children: ReactNode;
  busyLabel: string;
}) {
  return (
    <Button
      type="submit"
      disabled={busy}
      aria-disabled={busy}
      className="w-full"
    >
      {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
      {busy ? busyLabel : children}
    </Button>
  );
}

const subscribeNever = () => () => {};

/**
 * Whether the page is a secure context (HTTPS, or localhost). The prerendered HTML assumes it is; the browser then
 * says for real, before the person can type.
 */
export function useSecureContext(): boolean {
  return useSyncExternalStore(
    subscribeNever,
    () => window.isSecureContext,
    () => true,
  );
}
