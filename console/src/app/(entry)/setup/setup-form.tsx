"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import Link from "next/link";
import { useRouter } from "next/navigation";
import { useId, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

import { HttpsNotice } from "@/auth/entry-frame";
import {
  applyProblem,
  FormAlert,
  SubmitButton,
  useSecureContext,
  type FormMessage,
} from "@/auth/form-problems";
import { projectsRoute, signInRoute, useStartSession } from "@/auth/session";
import { CodeBlock } from "@/components/code-block";
import { TextField } from "@/auth/text-field";
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { apiFetch } from "@/lib/api/client";
import type { SessionBody } from "@/lib/api/types";

/** Code points after NFKC, as the server counts a password (spec 0010, AC-5). */
const passwordLength = (value: string) => [...value.normalize("NFKC")].length;

// The server's rules, so most mistakes show before a request (spec 0010, "Email rule", AC-5).
const setupSchema = z
  .object({
    setupToken: z
      .string()
      .trim()
      .min(1, "Enter the setup token from the logs."),
    name: z
      .string()
      .trim()
      .min(1, "Enter your name.")
      .max(100, "Use at most 100 characters."),
    email: z
      .string()
      .trim()
      .min(3, "Enter your email.")
      .max(254, "Use at most 254 characters.")
      .refine(
        (v) =>
          v.split("@").length === 2 && !v.startsWith("@") && !v.endsWith("@"),
        "Enter an email with one @, such as you@example.com.",
      )
      .refine((v) => !/\s/.test(v), "An email has no spaces."),
    password: z
      .string()
      .refine((v) => passwordLength(v) >= 12, "Use at least 12 characters.")
      .refine((v) => passwordLength(v) <= 256, "Use at most 256 characters."),
    confirm: z.string(),
    organizationName: z
      .string()
      .trim()
      .min(1, "Enter your organization's name.")
      .max(63, "Use at most 63 characters."),
  })
  .superRefine((value, ctx) => {
    if (
      value.password.trim().toLowerCase() ===
        value.email.trim().toLowerCase() &&
      value.email
    ) {
      ctx.addIssue({
        code: "custom",
        path: ["password"],
        message: "Your password must not be your email.",
      });
    }
    if (value.confirm !== value.password) {
      ctx.addIssue({
        code: "custom",
        path: ["confirm"],
        message: "The two passwords differ.",
      });
    }
  });

type SetupValues = z.infer<typeof setupSchema>;

const serverFields = {
  setup_token: "setupToken",
  name: "name",
  email: "email",
  password: "password",
  organization_name: "organizationName",
} as const;

/**
 * The first run form (spec 0010, "Entry screens"): the setup token from the logs, the admin's name, email and
 * password, and the organization name. On success the console holds the new session and opens the Projects page,
 * which shows "finishing setup" until the organization exists.
 */
export function SetupForm() {
  const id = useId();
  const router = useRouter();
  const startSession = useStartSession();
  const secure = useSecureContext();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<SetupValues>({
    resolver: zodResolver(setupSchema),
    defaultValues: {
      setupToken: "",
      name: "",
      email: "",
      password: "",
      confirm: "",
      organizationName: "",
    },
  });
  const { errors, isSubmitting } = form.formState;

  if (!secure) {
    return <HttpsNotice />;
  }

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const session = await apiFetch<SessionBody>("/setup/claim", {
        method: "POST",
        body: {
          setup_token: values.setupToken,
          email: values.email.trim(),
          name: values.name.trim(),
          password: values.password,
          organization_name: values.organizationName.trim(),
        },
      });
      startSession(session);
      router.replace(projectsRoute);
    } catch (error) {
      setMessage(
        applyProblem(form, error, serverFields, (problem) => {
          if (problem.code === "setup.token_invalid") {
            form.setError("setupToken", {
              type: "server",
              message:
                "This token does not match. Copy it again from the logs; the newest start's token counts.",
            });
            form.setFocus("setupToken");
            return {
              title: "The setup token is wrong",
              body: "Copy the token from the most recent log line, then try again.",
            };
          }
          if (problem.code === "setup.already_claimed") {
            return {
              title: "This instance is already set up",
              body: (
                <>
                  Sign in instead.{" "}
                  <Link
                    href={signInRoute}
                    className="rounded-sm font-medium text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring"
                  >
                    Go to sign in
                  </Link>
                </>
              ),
            };
          }
          return null;
        }),
      );
    }
  });

  const field = (name: keyof SetupValues) => ({
    id: `${id}-${name}`,
    "aria-invalid": errors[name] ? true : undefined,
    "aria-describedby": `${id}-${name}-error`,
  });

  return (
    <div className="flex flex-col gap-5">
      <div className="flex flex-col gap-2">
        <p className="text-small text-ink-muted">
          Find the setup token in the server logs:
        </p>
        <CodeBlock
          code={'docker compose logs orvano | grep "setup token"'}
          language="bash"
        />
      </div>
      <form noValidate onSubmit={submit} className="flex flex-col gap-5">
        <FieldGroup>
          <TextField
            label="Setup token"
            error={errors.setupToken}
            errorId={`${id}-setupToken-error`}
          >
            <Input
              {...field("setupToken")}
              {...form.register("setupToken")}
              autoComplete="off"
              spellCheck={false}
              className="font-mono"
              aria-required="true"
            />
          </TextField>
          <TextField
            label="Your name"
            error={errors.name}
            errorId={`${id}-name-error`}
          >
            <Input
              {...field("name")}
              {...form.register("name")}
              autoComplete="name"
              aria-required="true"
            />
          </TextField>
          <TextField
            label="Email"
            error={errors.email}
            errorId={`${id}-email-error`}
          >
            <Input
              {...field("email")}
              {...form.register("email")}
              type="email"
              autoComplete="email"
              spellCheck={false}
              aria-required="true"
            />
          </TextField>
          <TextField
            label="Password"
            error={errors.password}
            errorId={`${id}-password-error`}
            help={{
              id: `${id}-password-help`,
              text: "At least 12 characters. A long phrase is easiest to remember.",
            }}
          >
            <Input
              {...field("password")}
              aria-describedby={`${id}-password-help ${id}-password-error`}
              {...form.register("password")}
              type="password"
              autoComplete="new-password"
              aria-required="true"
            />
          </TextField>
          <TextField
            label="Confirm password"
            error={errors.confirm}
            errorId={`${id}-confirm-error`}
          >
            <Input
              {...field("confirm")}
              {...form.register("confirm")}
              type="password"
              autoComplete="new-password"
              aria-required="true"
            />
          </TextField>
          <TextField
            label="Organization name"
            error={errors.organizationName}
            errorId={`${id}-organizationName-error`}
          >
            <Input
              {...field("organizationName")}
              {...form.register("organizationName")}
              autoComplete="organization"
              aria-required="true"
            />
          </TextField>
        </FieldGroup>
        <FormAlert message={message} />
        <SubmitButton busy={isSubmitting} busyLabel="Setting up…">
          Set up Orvano
        </SubmitButton>
      </form>
    </div>
  );
}
