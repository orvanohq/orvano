import { Link, useRouter } from "@/router/navigation";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

import type { Session } from "@orvano/management";
import { OrvanoApiError } from "orvano";

import { EntryCard, HttpsNotice } from "@/auth/entry-frame";
import { BackToSignIn, linkClass } from "@/auth/entry-links";
import {
  applyProblem,
  FormAlert,
  SubmitButton,
  useSecureContext,
  type FormMessage,
} from "@/auth/form-problems";
import {
  forgotPasswordRoute,
  projectsRoute,
  sessionKey,
  useStartSession,
} from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { management } from "@/lib/api/transport";

/** Where the token waits between the first load and the reset, so a reload keeps the link working. */
const storageKey = "orvano.reset";

/** Code points after NFKC, as the server counts a password (spec 0010, AC-5). */
const passwordLength = (value: string) => [...value.normalize("NFKC")].length;

const resetSchema = z
  .object({
    password: z
      .string()
      .refine((v) => passwordLength(v) >= 12, "Use at least 12 characters.")
      .refine((v) => passwordLength(v) <= 256, "Use at most 256 characters."),
    confirm: z.string(),
  })
  .superRefine((value, ctx) => {
    if (value.confirm !== value.password) {
      ctx.addIssue({
        code: "custom",
        path: ["confirm"],
        message: "The two passwords differ.",
      });
    }
  });

type ResetValues = z.infer<typeof resetSchema>;

function store(token: string | null) {
  try {
    if (token) {
      window.sessionStorage.setItem(storageKey, token);
    } else {
      window.sessionStorage.removeItem(storageKey);
    }
  } catch {
    // Storage blocked: the link works for this page view only.
  }
}

/**
 * Reads the token once: from the link's `#fragment` (then stored and removed from the address bar), or from the
 * stored copy after a reload. `undefined` until read, `null` when there is none.
 */
function useResetToken(): string | null | undefined {
  const [token, setToken] = useState<string | null | undefined>(undefined);
  useEffect(() => {
    const fromHash = window.location.hash.slice(1);
    let found: string | null = null;
    if (fromHash) {
      store(fromHash);
      // Keep the router's entry state (its key and scroll position, spec 0074, AC-7).
      window.history.replaceState(
        window.history.state,
        "",
        window.location.pathname + window.location.search,
      );
      found = fromHash;
    } else {
      try {
        found = window.sessionStorage.getItem(storageKey);
      } catch {
        found = null;
      }
    }
    // Read once on mount, from the browser only: the page is prerendered without it.
    // eslint-disable-next-line react-hooks/set-state-in-effect
    setToken(found);
  }, []);
  return token;
}

/** Why the link cannot be used: not valid, or the answer to an earlier try was lost. */
type Dead = "invalid" | "lost";

function deadOf(error: unknown): Dead | null {
  if (!(error instanceof OrvanoApiError)) {
    return null;
  }
  if (error.code === "account.reset_token_invalid") {
    return "invalid";
  }
  if (error.code === "idempotency.response_unavailable") {
    return "lost";
  }
  return null;
}

/**
 * The reset password page (spec 0024, "Console"): a new password twice; success signs in and enters the console
 * through the session gate. A link that does not work says so and leads to the forgot password page.
 */
export function ResetPasswordForm() {
  const token = useResetToken();
  const secure = useSecureContext();
  const [dead, setDead] = useState<Dead | null>(null);
  const gone: Dead | null = token === null ? "invalid" : dead;

  useEffect(() => {
    if (gone) {
      store(null);
    }
  }, [gone]);

  if (gone) {
    return <DeadLink kind={gone} />;
  }

  if (!secure) {
    return (
      <EntryCard
        title="Choose a new password"
        headingId="reset-heading"
        description=""
      >
        <HttpsNotice />
      </EntryCard>
    );
  }

  if (token === undefined) {
    return (
      <EntryCard
        title="Choose a new password"
        headingId="reset-heading"
        description="Reading your reset link…"
      >
        <div
          aria-busy="true"
          aria-live="polite"
          className="h-40 w-full animate-pulse rounded-md bg-surface-subtle"
        >
          <span className="sr-only">Loading the reset link</span>
        </div>
      </EntryCard>
    );
  }

  return <ResetCard token={token!} onDead={setDead} />;
}

function ResetCard({
  token,
  onDead,
}: {
  token: string;
  onDead: (kind: Dead) => void;
}) {
  const id = useId();
  const router = useRouter();
  // Read the cached session, never subscribe: signed out, a second observer would fetch the errored session query
  // again, which sends the gate back to loading and unmounts this page.
  const signedIn = useQueryClient().getQueryData<Session>(sessionKey);
  const startSession = useStartSession();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<ResetValues>({
    resolver: zodResolver(resetSchema),
    defaultValues: { password: "", confirm: "" },
  });
  const { errors, isSubmitting } = form.formState;

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const session = await management.account.resetPassword({
        token,
        password: values.password,
      });
      store(null);
      startSession(session);
      router.replace(projectsRoute);
    } catch (error) {
      const kind = deadOf(error);
      if (kind) {
        onDead(kind);
        return;
      }
      setMessage(applyProblem(form, error, { password: "password" }));
    }
  });

  return (
    <EntryCard
      title="Choose a new password"
      headingId="reset-heading"
      description="Every session of your account ends, and you're signed in here with the new password."
    >
      {signedIn && (
        <p
          role="note"
          className="rounded-md border border-border bg-surface p-3 text-small text-ink-muted"
        >
          You&apos;re signed in as{" "}
          <span className="text-ink">{signedIn.account.email}</span>. Resetting
          signs that account out in this browser.
        </p>
      )}
      <form noValidate onSubmit={submit} className="flex flex-col gap-5">
        <FieldGroup>
          <TextField
            label="New password"
            error={errors.password}
            errorId={`${id}-password-error`}
            help={{
              id: `${id}-password-help`,
              text: "At least 12 characters, not your email. A long phrase is easiest to remember.",
            }}
          >
            <Input
              id={`${id}-password`}
              aria-invalid={errors.password ? true : undefined}
              aria-describedby={`${id}-password-help ${id}-password-error`}
              {...form.register("password")}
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
        <SubmitButton busy={isSubmitting} busyLabel="Setting password…">
          Set password
        </SubmitButton>
        <BackToSignIn onLeave={() => store(null)} />
      </form>
    </EntryCard>
  );
}

function DeadLink({ kind }: { kind: Dead }) {
  return (
    <EntryCard
      title="This reset link isn't valid"
      headingId="reset-heading"
      description=""
    >
      <div
        role="alert"
        className="flex flex-col gap-2 rounded-md border border-warning bg-warning-subtle p-4 text-body text-ink"
      >
        <p>
          This reset link isn&apos;t valid or has expired. Ask for a new one.{" "}
          <Link
            href={forgotPasswordRoute}
            className={linkClass}
            onClick={() => store(null)}
          >
            Get a new reset link
          </Link>
        </p>
        {kind === "lost" && <p>If you already reset your password, sign in.</p>}
      </div>
      <BackToSignIn onLeave={() => store(null)} />
    </EntryCard>
  );
}
