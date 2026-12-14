import { Link, useRouter } from "@/router/navigation";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useState, type ReactNode } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

import type { InvitationPreview, Session } from "@orvano/management";
import { OrvanoApiError } from "orvano";

import { EntryCard, HttpsNotice } from "@/auth/entry-frame";
import {
  applyProblem,
  FormAlert,
  SubmitButton,
  useSecureContext,
  type FormMessage,
} from "@/auth/form-problems";
import {
  projectsRoute,
  sessionKey,
  signInRoute,
  useStartSession,
} from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { management } from "@/lib/api/transport";
import { roleLabels } from "@/members/members";

/** Where the token waits between the first load and joining, so a reload keeps the link working. */
const storageKey = "orvano.invite";

/** Code points after NFKC, as the server counts a password (spec 0010, AC-5). */
const passwordLength = (value: string) => [...value.normalize("NFKC")].length;

const joinSchema = z
  .object({
    name: z
      .string()
      .trim()
      .min(1, "Enter your name.")
      .max(100, "Use at most 100 characters."),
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

type JoinValues = z.infer<typeof joinSchema>;

const serverFields = { name: "name", password: "password" } as const;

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
function useInviteToken(): string | null | undefined {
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

/** The message for a link that cannot be used, and whether it ended the stored token. */
type Dead = "invalid" | "expired" | "taken";

const linkClass =
  "rounded-sm font-medium text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring";

function deadOf(error: unknown): Dead | null {
  if (!(error instanceof OrvanoApiError)) {
    return null;
  }
  if (
    error.code === "invitation.invalid" ||
    error.code === "idempotency.response_unavailable"
  ) {
    return "invalid";
  }
  if (error.code === "invitation.expired") {
    return "expired";
  }
  if (error.code === "invitation.email_taken") {
    return "taken";
  }
  return null;
}

/**
 * The invite page (spec 0011, "Invite page"): who invited you, to which organization and with which role, then
 * your name and a password. Joining starts your session and goes through "finishing setup" to the Projects page.
 */
export function InviteForm() {
  const token = useInviteToken();
  const secure = useSecureContext();
  const preview = useQuery({
    queryKey: ["invitation", token],
    queryFn: ({ signal }) =>
      management.invitation.preview(
        { invitation_token: token ?? "" },
        { signal },
      ),
    enabled: Boolean(token),
    retry: false,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  });
  const [dead, setDead] = useState<Dead | null>(null);
  const previewDead = deadOf(preview.error);
  const gone: Dead | null = token === null ? "invalid" : (dead ?? previewDead);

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
      <EntryCard title="Join Orvano" headingId="invite-heading" description="">
        <HttpsNotice />
      </EntryCard>
    );
  }

  if (token === undefined || preview.isPending) {
    return (
      <EntryCard
        title="Join Orvano"
        headingId="invite-heading"
        description="Reading your invite link…"
      >
        <div
          aria-busy="true"
          aria-live="polite"
          className="h-40 w-full animate-pulse rounded-md bg-surface-subtle"
        >
          <span className="sr-only">Loading the invitation</span>
        </div>
      </EntryCard>
    );
  }

  if (preview.isError) {
    const problem = preview.error;
    return (
      <EntryCard
        title="Join Orvano"
        headingId="invite-heading"
        description="The invitation could not be read."
      >
        <div
          role="alert"
          className="flex flex-col gap-2 rounded-md border border-danger bg-danger-subtle p-4 text-body text-ink"
        >
          <p className="font-semibold">
            {problem instanceof OrvanoApiError
              ? problem.detail
              : "Could not reach Orvano"}
          </p>
          <p>
            {problem instanceof OrvanoApiError
              ? problem.hint
              : "Check that the server is running, then reload this page."}
          </p>
        </div>
      </EntryCard>
    );
  }

  return (
    <JoinCard
      token={token!}
      invitation={preview.data}
      onDead={(kind) => setDead(kind)}
    />
  );
}

function JoinCard({
  token,
  invitation,
  onDead,
}: {
  token: string;
  invitation: InvitationPreview;
  onDead: (kind: Dead) => void;
}) {
  const id = useId();
  const router = useRouter();
  // Read the cached session, never subscribe: signed out, a second observer would fetch the errored session query
  // again, which sends the gate back to loading and unmounts this page.
  const signedIn = useQueryClient().getQueryData<Session>(sessionKey);
  const startSession = useStartSession();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<JoinValues>({
    resolver: zodResolver(joinSchema),
    defaultValues: { name: "", password: "", confirm: "" },
  });
  const { errors, isSubmitting } = form.formState;
  const role = roleLabels[invitation.role].toLowerCase();

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const session = await management.invitation.accept({
        token,
        name: values.name.trim(),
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
      setMessage(applyProblem(form, error, serverFields));
    }
  });

  return (
    <EntryCard
      title={`Join ${invitation.organization.name} on Orvano`}
      headingId="invite-heading"
      description={
        invitation.invited_by_name
          ? `${invitation.invited_by_name} invited you as ${role === "admin" ? "an" : "a"} ${role}.`
          : `You were invited as ${role === "admin" ? "an" : "a"} ${role}.`
      }
    >
      {signedIn && (
        <p
          role="note"
          className="rounded-md border border-border bg-surface p-3 text-small text-ink-muted"
        >
          You&apos;re signed in as{" "}
          <span className="text-ink">{signedIn.account.email}</span>. Joining
          signs that account out in this browser.
        </p>
      )}
      <form noValidate onSubmit={submit} className="flex flex-col gap-5">
        <FieldGroup>
          <TextField
            label="Email"
            error={undefined}
            errorId={`${id}-email-error`}
          >
            <Input
              id={`${id}-email`}
              value={invitation.email}
              readOnly
              autoComplete="username"
            />
          </TextField>
          <TextField
            label="Your name"
            error={errors.name}
            errorId={`${id}-name-error`}
          >
            <Input
              id={`${id}-name`}
              aria-invalid={errors.name ? true : undefined}
              aria-describedby={`${id}-name-error`}
              {...form.register("name")}
              autoComplete="name"
              aria-required="true"
            />
          </TextField>
          <TextField
            label="Password"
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
            label="Confirm password"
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
        <SubmitButton busy={isSubmitting} busyLabel="Joining…">
          Join
        </SubmitButton>
      </form>
    </EntryCard>
  );
}

function DeadLink({ kind }: { kind: Dead }) {
  const signIn = (
    <Link href={signInRoute} className={linkClass} onClick={() => store(null)}>
      Go to sign in
    </Link>
  );
  const content: Record<Dead, { title: string; body: ReactNode }> = {
    invalid: {
      title: "This invite link isn't valid",
      body: (
        <>
          It may have been used or revoked. Ask an admin for a new link. If you
          already joined, sign in. {signIn}
        </>
      ),
    },
    expired: {
      title: "This invite link has expired",
      body: "Ask an admin for a new link.",
    },
    taken: {
      title: "An account with this email already exists",
      body: <>Sign in instead. {signIn}</>,
    },
  };

  return (
    <EntryCard
      title={content[kind].title}
      headingId="invite-heading"
      description=""
    >
      <div
        role="alert"
        className="flex flex-col gap-2 rounded-md border border-warning bg-warning-subtle p-4 text-body text-ink"
      >
        <p>{content[kind].body}</p>
      </div>
    </EntryCard>
  );
}
