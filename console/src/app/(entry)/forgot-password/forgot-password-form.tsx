"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useId, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

import { accountEmailsDocs, EntryCard, HttpsNotice } from "@/auth/entry-frame";
import {
  applyProblem,
  FormAlert,
  SubmitButton,
  useSecureContext,
  type FormMessage,
} from "@/auth/form-problems";
import { BackToSignIn, linkClass } from "@/auth/entry-links";
import { TextField } from "@/auth/text-field";
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { management } from "@/lib/api/transport";

const forgotSchema = z.object({
  email: z.string().trim().min(1, "Enter your email."),
});

type ForgotValues = z.infer<typeof forgotSchema>;

/**
 * Forgot password (spec 0024, AC-18): an email and "Send reset link". The answer is the same whether or not an
 * account uses the email, so the page says so in those words.
 */
export function ForgotPasswordForm() {
  const id = useId();
  const secure = useSecureContext();
  const [sentTo, setSentTo] = useState<string | null>(null);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<ForgotValues>({
    resolver: zodResolver(forgotSchema),
    defaultValues: { email: "" },
  });
  const { errors, isSubmitting } = form.formState;

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    const email = values.email.trim();
    try {
      await management.account.sendPasswordReset({ email });
      setSentTo(email);
    } catch (error) {
      setMessage(
        applyProblem(form, error, { email: "email" }, (problem) =>
          problem.code === "account.email_not_configured"
            ? {
                title: "Email isn't set up on this instance",
                body: (
                  <>
                    {problem.hint}{" "}
                    <a href={accountEmailsDocs} className={linkClass}>
                      How to reset it on the server
                    </a>
                  </>
                ),
              }
            : null,
        ),
      );
    }
  });

  return (
    <EntryCard
      title="Reset your password"
      headingId="forgot-heading"
      description={
        sentTo
          ? ""
          : "Enter the email you sign in with. We'll email you a link to set a new password."
      }
    >
      {!secure ? (
        <HttpsNotice />
      ) : sentTo ? (
        <div className="flex flex-col gap-4">
          <p
            role="status"
            className="rounded-md border border-border bg-surface-subtle p-4 text-body text-ink"
          >
            If an account uses <span className="font-medium">{sentTo}</span>, we
            sent a link to reset its password. The link works for a limited
            time.
          </p>
          <BackToSignIn />
        </div>
      ) : (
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
          </FieldGroup>
          <FormAlert message={message} />
          <SubmitButton busy={isSubmitting} busyLabel="Sending…">
            Send reset link
          </SubmitButton>
          <BackToSignIn />
        </form>
      )}
      <p className="text-small text-ink-muted">
        No access to email? An admin can reset it on the server.{" "}
        <a href={accountEmailsDocs} className={linkClass}>
          How to reset it on the server
        </a>
      </p>
    </EntryCard>
  );
}
