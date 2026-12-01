"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useId, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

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
import { apiFetch } from "@/lib/api/client";
import type { AccountBody } from "@/lib/api/types";

import { applyProblem, FormAlert, type FormMessage } from "./form-problems";
import { TextField } from "./text-field";

const passwordLength = (value: string) => [...value.normalize("NFKC")].length;

const schema = z
  .object({
    current: z.string().min(1, "Enter your current password."),
    next: z
      .string()
      .refine((v) => passwordLength(v) >= 12, "Use at least 12 characters.")
      .refine((v) => passwordLength(v) <= 256, "Use at most 256 characters."),
    confirm: z.string(),
  })
  .superRefine((value, ctx) => {
    if (value.confirm !== value.next) {
      ctx.addIssue({
        code: "custom",
        path: ["confirm"],
        message: "The two passwords differ.",
      });
    }
  });

type Values = z.infer<typeof schema>;

/**
 * Change password (spec 0010, AC-14): the current password and the new one, twice. Every other session ends; this
 * one gets a new cookie and CSRF token, so the console reads the session again.
 */
export function ChangePasswordDialog({
  open,
  onOpenChange,
  onCloseAutoFocus,
  onChanged,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onCloseAutoFocus: (event: Event) => void;
  onChanged: () => void;
}) {
  const id = useId();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [done, setDone] = useState(false);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: { current: "", next: "", confirm: "" },
  });
  const { errors, isSubmitting } = form.formState;

  const change = (open: boolean) => {
    if (!open) {
      form.reset();
      setMessage(null);
      setDone(false);
    }
    onOpenChange(open);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      await apiFetch<AccountBody>("/account", {
        method: "PATCH",
        body: { current_password: values.current, new_password: values.next },
      });
      setDone(true);
      onChanged();
    } catch (error) {
      setMessage(
        applyProblem(
          form,
          error,
          { current_password: "current", new_password: "next" },
          (problem) => {
            if (problem.code === "account.current_password_wrong") {
              form.setError("current", {
                type: "server",
                message: "This is not your current password.",
              });
              form.setFocus("current");
              return {
                title: "The current password is wrong",
                body: "Wrong guesses count toward the sign in lock.",
              };
            }
            return null;
          },
        ),
      );
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>Change password</DialogTitle>
          <DialogDescription>
            {done
              ? "Your password is changed."
              : "Every other device is signed out. You stay signed in here."}
          </DialogDescription>
        </DialogHeader>
        {done ? (
          <>
            <p
              role="status"
              className="rounded-md border border-success bg-success-subtle p-3 text-body text-ink"
            >
              Done. Other devices need the new password to sign in.
            </p>
            <DialogFooter>
              <Button onClick={() => change(false)}>Close</Button>
            </DialogFooter>
          </>
        ) : (
          <form noValidate onSubmit={submit} className="flex flex-col gap-4">
            <FieldGroup>
              <TextField
                label="Current password"
                error={errors.current}
                errorId={`${id}-current-error`}
              >
                <Input
                  id={`${id}-current`}
                  aria-invalid={errors.current ? true : undefined}
                  aria-describedby={`${id}-current-error`}
                  {...form.register("current")}
                  type="password"
                  autoComplete="current-password"
                  aria-required="true"
                />
              </TextField>
              <TextField
                label="New password"
                error={errors.next}
                errorId={`${id}-next-error`}
                help={{
                  id: `${id}-next-help`,
                  text: "At least 12 characters, not your email.",
                }}
              >
                <Input
                  id={`${id}-next`}
                  aria-invalid={errors.next ? true : undefined}
                  aria-describedby={`${id}-next-help ${id}-next-error`}
                  {...form.register("next")}
                  type="password"
                  autoComplete="new-password"
                  aria-required="true"
                />
              </TextField>
              <TextField
                label="Confirm new password"
                error={errors.confirm}
                errorId={`${id}-confirm-error`}
              >
                <Input
                  id={`${id}-confirm`}
                  aria-invalid={errors.confirm ? true : undefined}
                  aria-describedby={`${id}-confirm-error`}
                  {...form.register("confirm")}
                  type="password"
                  autoComplete="new-password"
                  aria-required="true"
                />
              </TextField>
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
                {isSubmitting ? "Changing…" : "Change password"}
              </Button>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
}
