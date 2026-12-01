"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useRouter } from "next/navigation";
import { useId, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

import { firstRunDocs, HttpsNotice } from "@/auth/entry-frame";
import {
  applyProblem,
  FormAlert,
  SubmitButton,
  useSecureContext,
  type FormMessage,
} from "@/auth/form-problems";
import { safeNext, useStartSession } from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { apiFetch, waitInWords } from "@/lib/api/client";
import type { SessionBody } from "@/lib/api/types";

const signInSchema = z.object({
  email: z.string().trim().min(1, "Enter your email."),
  password: z.string().min(1, "Enter your password."),
});

type SignInValues = z.infer<typeof signInSchema>;

/**
 * Sign in (spec 0010, "Entry screens"). On success the console holds the new session and returns to `next` when it
 * is a path under `/console/`, else opens the Projects page.
 */
export function SignInForm() {
  const id = useId();
  const router = useRouter();
  const startSession = useStartSession();
  const secure = useSecureContext();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<SignInValues>({
    resolver: zodResolver(signInSchema),
    defaultValues: { email: "", password: "" },
  });
  const { errors, isSubmitting } = form.formState;

  if (!secure) {
    return <HttpsNotice />;
  }

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const session = await apiFetch<SessionBody>("/account/sessions", {
        method: "POST",
        body: { email: values.email.trim(), password: values.password },
      });
      startSession(session);
      router.replace(
        safeNext(new URLSearchParams(window.location.search).get("next")),
      );
    } catch (error) {
      setMessage(
        applyProblem(
          form,
          error,
          { email: "email", password: "password" },
          (problem) => {
            if (problem.code === "auth.invalid_credentials") {
              form.setValue("password", "");
              form.setFocus("password");
              return {
                title: "The email or the password is wrong",
                body: "Check both and try again.",
              };
            }
            if (problem.code === "auth.sign_in_throttled") {
              return {
                title: "Too many failed sign ins",
                body: `This email is locked for a while. Try again in ${waitInWords(problem.retryAfter ?? 60)}, or reset the password on the server.`,
              };
            }
            return null;
          },
        ),
      );
    }
  });

  return (
    <form noValidate onSubmit={submit} className="flex flex-col gap-5">
      <FieldGroup>
        <TextField
          label="Email"
          error={errors.email}
          errorId={`${id}-email-error`}
        >
          <Input
            id={`${id}-email`}
            aria-invalid={errors.email ? true : undefined}
            aria-describedby={`${id}-email-error`}
            {...form.register("email")}
            type="email"
            autoComplete="username"
            spellCheck={false}
            aria-required="true"
          />
        </TextField>
        <TextField
          label="Password"
          error={errors.password}
          errorId={`${id}-password-error`}
        >
          <Input
            id={`${id}-password`}
            aria-invalid={errors.password ? true : undefined}
            aria-describedby={`${id}-password-error`}
            {...form.register("password")}
            type="password"
            autoComplete="current-password"
            aria-required="true"
          />
        </TextField>
      </FieldGroup>
      <FormAlert message={message} />
      <SubmitButton busy={isSubmitting} busyLabel="Signing in…">
        Sign in
      </SubmitButton>
      <p className="text-small text-ink-muted">
        Lost your password? It is reset on the server with one command.{" "}
        <a
          href={firstRunDocs}
          className="rounded-sm font-medium text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring"
        >
          How to reset it
        </a>
      </p>
    </form>
  );
}
