import { zodResolver } from "@hookform/resolvers/zod";
import type { CliLoginRequest } from "@orvano/management";
import { Loader2 } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useEffect, useId, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

import { EntryCard, HttpsNotice } from "@/auth/entry-frame";
import { linkClass } from "@/auth/entry-links";
import {
  applyProblem,
  FormAlert,
  SubmitButton,
  useSecureContext,
  type FormMessage,
} from "@/auth/form-problems";
import { signOut, useEndSession, useSession } from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { Button } from "@/components/ui/button";
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { management } from "@/lib/api/transport";
import { When } from "@/components/when";

const codeSchema = z.object({
  code: z.string().trim().min(1, "Enter the code your terminal shows."),
});

type CodeValues = z.infer<typeof codeSchema>;

type Step =
  | { kind: "code" }
  | { kind: "review"; request: CliLoginRequest }
  | { kind: "done"; request: CliLoginRequest };

/** What a failed lookup or decision says, by its code; anything else falls back to the problem's own words. */
function explain(problem: OrvanoApiError): FormMessage | null {
  switch (problem.code) {
    case "auth.cli_login_not_found":
      return {
        title: "No CLI sign in has this code",
        body: "Check the code your terminal shows. A code works for 10 minutes; if it ran out, run orvano login again.",
      };
    case "auth.cli_login_decided":
      return {
        title: "This CLI sign in was already decided",
        body: "Someone approved or denied it already. Run orvano login again if you still need to sign in.",
      };
    default:
      return null;
  }
}

/**
 * The CLI sign in approval (spec 0031, AC-6): who you approve as, the code your terminal shows (typed, never taken
 * from the address), the request's details, then Approve or Deny. The result comes from the decision's own answer.
 */
export function DeviceApproval() {
  const id = useId();
  const secure = useSecureContext();
  const session = useSession();
  const endSession = useEndSession();
  const [step, setStep] = useState<Step>({ kind: "code" });
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [deciding, setDeciding] = useState<"approve" | "deny" | null>(null);
  const [leaving, setLeaving] = useState(false);
  const form = useForm<CodeValues>({
    resolver: zodResolver(codeSchema),
    defaultValues: { code: "" },
  });
  const { errors, isSubmitting } = form.formState;

  // Each step change moves focus to its heading, so a keyboard or screen reader user starts at the new content.
  const first = useRef(true);
  useEffect(() => {
    if (first.current) {
      first.current = false;
      return;
    }
    const heading = document.getElementById(`${id}-heading`);
    heading?.setAttribute("tabindex", "-1");
    heading?.focus();
  }, [id, step.kind]);

  if (!session) {
    return null;
  }

  const role = session.role;
  const email = session.account.email;

  const lookUp = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const request = await management.cliLogin.get(values.code.trim());
      setStep({ kind: "review", request });
    } catch (error) {
      setMessage(applyProblem(form, error, {}, explain));
    }
  });

  async function decide(decision: "approve" | "deny", code: string) {
    setMessage(null);
    setDeciding(decision);
    try {
      const request =
        decision === "approve"
          ? await management.cliLogin.approve(code)
          : await management.cliLogin.deny(code);
      setStep({ kind: "done", request });
    } catch (error) {
      setMessage(applyProblem(form, error, {}, explain));
    } finally {
      setDeciding(null);
    }
  }

  async function leave() {
    setLeaving(true);
    try {
      await signOut(false, session?.account.id);
    } finally {
      endSession();
    }
  }

  const who = (
    <p className="text-small text-ink-muted">
      Approving as <span className="font-medium text-ink">{email}</span> (
      {role ?? "no role"}).{" "}
      <button
        type="button"
        onClick={() => void leave()}
        disabled={leaving}
        className={linkClass}
      >
        Not you? Sign out
      </button>
    </p>
  );

  if (!secure) {
    return (
      <EntryCard title="Approve a CLI sign in" description="">
        <HttpsNotice />
      </EntryCard>
    );
  }

  if (step.kind === "done") {
    const approved = step.request.status === "approved";
    return (
      <EntryCard
        title={approved ? "CLI sign in approved" : "CLI sign in denied"}
        headingId={`${id}-heading`}
        description=""
      >
        <p
          role="status"
          className="rounded-md border border-border bg-surface-subtle p-4 text-body text-ink"
        >
          {approved ? (
            <>
              <span className="font-medium">{step.request.client_name}</span> is
              now signed in as {email}. Go back to your terminal.
            </>
          ) : (
            <>
              <span className="font-medium">{step.request.client_name}</span>{" "}
              gets no access. Your terminal will say the sign in was denied.
            </>
          )}
        </p>
        <p className="text-body text-ink-muted">You can close this tab.</p>
      </EntryCard>
    );
  }

  if (step.kind === "review") {
    const request = step.request;
    return (
      <EntryCard
        title="Approve this CLI?"
        headingId={`${id}-heading`}
        description="Only approve a sign in you started yourself, in a terminal you trust."
      >
        {who}
        <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 rounded-md border border-border p-4 text-body">
          <dt className="text-ink-muted">Code</dt>
          <dd className="font-mono text-ink">{request.user_code}</dd>
          <dt className="text-ink-muted">CLI</dt>
          {/* Chosen by whoever started the request: plain text, never markup. */}
          <dd className="break-words text-ink">{request.client_name}</dd>
          <dt className="text-ink-muted">Its address</dt>
          <dd className="font-mono text-ink">
            {request.client_ip ?? "Unknown"}
          </dd>
          <dt className="text-ink-muted">Your address</dt>
          <dd className="font-mono text-ink">
            {request.approver_ip ?? "Unknown"}
          </dd>
          <dt className="text-ink-muted">Started</dt>
          <dd className="text-ink">
            <When value={request.created_at} fallback="Never" />
          </dd>
        </dl>
        <p className="text-body text-ink">
          {role
            ? `This gives the CLI your ${role} access to this instance.`
            : "You have no role in this organization, so the CLI could only read its own session."}
        </p>
        <FormAlert message={message} />
        <div className="flex flex-col gap-2 sm:flex-row-reverse">
          <Button
            type="button"
            className="sm:flex-1"
            disabled={deciding !== null}
            onClick={() => void decide("approve", request.user_code)}
          >
            {deciding === "approve" && (
              <Loader2 aria-hidden="true" className="animate-spin" />
            )}
            {deciding === "approve" ? "Approving…" : "Approve"}
          </Button>
          <Button
            type="button"
            variant="secondary"
            className="sm:flex-1"
            disabled={deciding !== null}
            onClick={() => void decide("deny", request.user_code)}
          >
            {deciding === "deny" && (
              <Loader2 aria-hidden="true" className="animate-spin" />
            )}
            {deciding === "deny" ? "Denying…" : "Deny"}
          </Button>
        </div>
        <button
          type="button"
          className={`w-fit ${linkClass}`}
          disabled={deciding !== null}
          onClick={() => {
            setMessage(null);
            form.reset({ code: "" });
            setStep({ kind: "code" });
          }}
        >
          Use a different code
        </button>
      </EntryCard>
    );
  }

  return (
    <EntryCard
      title="Approve a CLI sign in"
      headingId={`${id}-heading`}
      description="Type the code that orvano login shows in your terminal."
    >
      {who}
      <form noValidate onSubmit={lookUp} className="flex flex-col gap-5">
        <FieldGroup>
          <TextField
            label="Code"
            error={errors.code}
            errorId={`${id}-code-error`}
            help={{ id: `${id}-code-help`, text: "Like BCDF-GHJK." }}
          >
            <Input
              id={`${id}-code`}
              aria-invalid={errors.code ? true : undefined}
              aria-describedby={`${id}-code-help ${id}-code-error`}
              {...form.register("code")}
              autoComplete="off"
              autoCapitalize="characters"
              spellCheck={false}
              aria-required="true"
              className="font-mono uppercase"
            />
          </TextField>
        </FieldGroup>
        <FormAlert message={message} />
        <SubmitButton busy={isSubmitting} busyLabel="Looking up…">
          Continue
        </SubmitButton>
      </form>
    </EntryCard>
  );
}
