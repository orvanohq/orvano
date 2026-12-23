import { OrvanoApiError } from "orvano";
import { LoadError } from "@/components/states/load-error";
import { zodResolver } from "@hookform/resolvers/zod";
import type {
  AgentAuthorizationRequest,
  Project,
  Session,
} from "@orvano/management";
import { Loader2, TriangleAlert } from "lucide-react";
import { Link } from "@/router/navigation";
import {
  useEffect,
  useId,
  useRef,
  useState,
  useSyncExternalStore,
} from "react";
import { Controller, useForm } from "react-hook-form";
import { z } from "zod";

import { EntryCard, HttpsNotice } from "@/auth/entry-frame";
import { linkClass } from "@/auth/entry-links";
import {
  applyProblem,
  FormAlert,
  useSecureContext,
  type FormMessage,
} from "@/auth/form-problems";
import { hasRole } from "@/auth/roles";
import {
  authorizeError,
  projectsRoute,
  signOut,
  useEndSession,
  useSession,
} from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { Button } from "@/components/ui/button";
import { FieldError, FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import {
  AgentScopeFieldset,
  DryRunField,
  LifetimeFieldset,
} from "@/ai/agents/agent-token-fields";
import { agentScopes } from "@/ai/agents/agent-tokens";
import { nameSchema, useAllProjects } from "@/projects/projects";

import {
  approve,
  deny,
  explain,
  fragmentMessage,
  initialScopes,
  useAgentAuthorization,
} from "./consent";
import { When } from "@/components/when";
import { formatDate, whenText } from "@/lib/time";

const schema = z.object({
  project: z.string().min(1, "Choose a project."),
  name: nameSchema,
  scopes: z.array(z.enum(agentScopes)).min(1, "Choose at least one scope."),
  lifetime: z.enum(["3600", "28800", "86400", "604800", "2592000"]),
  dryRunOnly: z.boolean(),
});

type Values = z.infer<typeof schema>;

const serverFields = { name: "name", scopes: "scopes" } as const;

/** Follows the fragment, so a new `#error=` on an open page shows without a reload. */
function subscribeToHash(onChange: () => void) {
  window.addEventListener("hashchange", onChange);
  return () => window.removeEventListener("hashchange", onChange);
}

/**
 * `/console/authorize/` (spec 0063, AC-22). An `#error=` fragment from `/oauth/authorize` shows alone; otherwise the
 * page reads the sign in request waiting in this browser and lets a developer or admin allow it into one project, or
 * anyone signed in deny it. The fragment is read only in the browser, so the static page renders nothing first.
 */
export function AgentConsent() {
  const error = useSyncExternalStore(
    subscribeToHash,
    () => authorizeError() ?? "",
    () => null,
  );
  if (error === null) {
    return null;
  }
  return error !== "" ? <FragmentError code={error} /> : <Consent />;
}

function FragmentError({ code }: { code: string }) {
  return (
    <EntryCard
      title="This sign in cannot go on"
      description="Nothing was shared with the app."
    >
      <FormAlert message={fragmentMessage(code)} />
    </EntryCard>
  );
}

type Done = { origin: string; approved: boolean };

function Consent() {
  const id = useId();
  const secure = useSecureContext();
  const session = useSession();
  const endSession = useEndSession();
  const request = useAgentAuthorization(secure && session !== undefined);
  const canApprove = hasRole(session?.role ?? null, "developer");
  const projects = useAllProjects(secure && canApprove);
  const [leaving, setLeaving] = useState(false);
  const [done, setDone] = useState<Done | null>(null);

  // The finished step takes focus, so a screen reader hears where the browser goes next.
  const status = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    status.current?.focus();
  }, [done]);

  if (!session) {
    return null;
  }

  if (!secure) {
    return (
      <EntryCard title="Connect an agent" description="">
        <HttpsNotice />
      </EntryCard>
    );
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
      Signed in as{" "}
      <span className="font-medium text-ink">{session.account.email}</span> (
      {session.role ?? "no role"}).{" "}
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

  if (done) {
    return (
      <EntryCard
        title={done.approved ? "Access allowed" : "Access denied"}
        description=""
      >
        <p
          ref={status}
          tabIndex={-1}
          role="status"
          className="rounded-md border border-border bg-surface-subtle p-4 text-body text-ink"
        >
          Returning you to{" "}
          <span className="font-mono font-medium">{done.origin}</span>…
        </p>
      </EntryCard>
    );
  }

  if (request.isPending || (canApprove && projects.isPending)) {
    return (
      <EntryCard title="Connect an agent" description="">
        <p
          role="status"
          aria-busy="true"
          className="flex items-center gap-2 text-body text-ink-muted"
        >
          <Loader2 aria-hidden="true" className="size-4 animate-spin" />
          Reading the sign in request…
        </p>
      </EntryCard>
    );
  }

  if (request.isError) {
    return (
      <EntryCard title="Connect an agent" description="">
        {who}
        <FormAlert message={explain(request.error)} />
        {/* A 4xx is the server's word on this request; anything else may pass. */}
        {!(
          request.error instanceof OrvanoApiError && request.error.status < 500
        ) && (
          <Button
            variant="secondary"
            onClick={() => void request.refetch()}
            disabled={request.isFetching}
            className="self-start"
          >
            Try again
          </Button>
        )}
      </EntryCard>
    );
  }

  const finish = (redirect: string | null, approved: boolean) => {
    if (redirect === null) {
      return;
    }
    setDone({ origin: request.data.redirect_origin, approved });
    window.location.assign(redirect);
  };

  return (
    <EntryCard
      title="Connect an agent to Orvano?"
      description="Only allow a sign in you started yourself, from an app you trust."
    >
      {who}
      <ClientDetails request={request.data} />
      {canApprove ? (
        <ApproveForm
          id={id}
          request={request.data}
          // The first project is the default once they are read; a later read, good or failed, keeps what was chosen.
          key={projects.data ? "read" : "waiting"}
          projects={projects.data ?? []}
          projectsFailed={
            projects.isError
              ? {
                  error: projects.error,
                  retry: () => void projects.refetch(),
                }
              : null
          }
          onDone={finish}
        />
      ) : (
        <DenyOnly session={session} onDone={finish} />
      )}
    </EntryCard>
  );
}

/** Who asks, where the browser goes back to, and from where (AC-22). Every value the app chose is plain text. */
function ClientDetails({ request }: { request: AgentAuthorizationRequest }) {
  const metadata = request.client.kind === "metadata_document";
  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-col gap-1 rounded-md border border-border p-4">
        {metadata ? (
          <>
            <p className="text-small text-ink-muted">Published by</p>
            <p className="break-all font-mono text-h2 text-ink">
              {request.client_host}
            </p>
            <p className="break-words text-body text-ink">
              {request.client.name}
            </p>
          </>
        ) : (
          <>
            <p className="text-small text-ink-muted">Name given by the app</p>
            <p className="break-words text-h2 text-ink">
              {request.client.name}
            </p>
            <p className="text-small text-ink-muted">
              Orvano cannot verify this name. The app registered{" "}
              {registeredText(request.client_created_at)}.
            </p>
          </>
        )}
      </div>
      <p className="text-body text-ink">
        Returns you to{" "}
        <span className="break-all font-mono font-semibold">
          {request.redirect_origin}
        </span>
      </p>
      {request.redirect_loopback && (
        <p className="flex items-start gap-2 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
          <TriangleAlert
            aria-hidden="true"
            className="mt-0.5 size-4 shrink-0 text-warning"
          />
          This app runs on your own computer. Continue only if you started this
          sign in yourself.
        </p>
      )}
      <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 text-small">
        <dt className="text-ink-muted">Its address</dt>
        <dd className="font-mono text-ink">{request.client_ip ?? "Unknown"}</dd>
        <dt className="text-ink-muted">Your address</dt>
        <dd className="font-mono text-ink">
          {request.approver_ip ?? "Unknown"}
        </dd>
        <dt className="text-ink-muted">Started</dt>
        <dd className="text-ink">
          <When value={request.created_at} fallback="Never" />
        </dd>
      </dl>
    </div>
  );
}

function ApproveForm({
  id,
  request,
  projects,
  projectsFailed,
  onDone,
}: {
  id: string;
  request: AgentAuthorizationRequest;
  projects: Project[];
  projectsFailed: { error: unknown; retry: () => void } | null;
  onDone: (redirect: string | null, approved: boolean) => void;
}) {
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [denying, setDenying] = useState(false);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: {
      project: projects.length === 1 ? projects[0].id : "",
      name: request.suggested_name,
      scopes: initialScopes(request.requested_scopes),
      lifetime: "28800",
      dryRunOnly: false,
    },
  });
  const { errors, isSubmitting } = form.formState;
  const busy = isSubmitting || denying;

  const allow = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const decision = await approve(values.project, {
        request_tag: request.request_tag,
        name: values.name,
        scopes: values.scopes,
        expires_in_seconds: Number(values.lifetime),
        dry_run_only: values.dryRunOnly,
      });
      onDone(decision.redirect_to, true);
    } catch (error) {
      setMessage(applyProblem(form, error, serverFields, () => explain(error)));
    }
  });

  async function refuse() {
    setMessage(null);
    setDenying(true);
    try {
      const decision = await deny();
      onDone(decision.redirect_to, false);
    } catch (error) {
      setMessage(explain(error));
    } finally {
      setDenying(false);
    }
  }

  if (projects.length === 0) {
    return (
      <div className="flex flex-col gap-4">
        {projectsFailed ? (
          <LoadError {...projectsFailed} />
        ) : (
          <p className="text-body text-ink">
            An agent works in one project.{" "}
            <Link href={projectsRoute} className={linkClass}>
              Create a project first
            </Link>
            , then start the sign in again from your app.
          </p>
        )}
        <FormAlert message={message} />
        <Button
          type="button"
          variant="secondary"
          disabled={busy}
          onClick={() => void refuse()}
        >
          {denying && <Loader2 aria-hidden="true" className="animate-spin" />}
          Deny
        </Button>
      </div>
    );
  }

  return (
    <form noValidate onSubmit={allow} className="flex flex-col gap-5">
      <FieldGroup>
        <Controller
          control={form.control}
          name="project"
          render={({ field }) => (
            <div className="flex flex-col gap-2">
              <label
                htmlFor={`${id}-project`}
                className="text-small font-medium text-ink"
              >
                Project
              </label>
              <Select
                value={field.value || undefined}
                onValueChange={field.onChange}
                disabled={busy}
              >
                <SelectTrigger
                  id={`${id}-project`}
                  className="w-full"
                  aria-required="true"
                  aria-invalid={errors.project ? true : undefined}
                  aria-describedby={`${id}-project-error`}
                >
                  <SelectValue placeholder="Choose a project" />
                </SelectTrigger>
                <SelectContent>
                  {projects.map((project) => (
                    <SelectItem key={project.id} value={project.id}>
                      {project.name}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
              <FieldError id={`${id}-project-error`}>
                {errors.project?.message}
              </FieldError>
            </div>
          )}
        />
        <TextField
          label="Token name"
          error={errors.name}
          errorId={`${id}-name-error`}
        >
          <Input
            id={`${id}-name`}
            aria-invalid={errors.name ? true : undefined}
            aria-describedby={`${id}-name-error`}
            aria-required="true"
            autoComplete="off"
            {...form.register("name")}
          />
        </TextField>
        <Controller
          control={form.control}
          name="scopes"
          render={({ field }) => (
            <AgentScopeFieldset
              id={id}
              value={field.value}
              onChange={field.onChange}
              error={errors.scopes?.message}
              adminRequested={request.requested_scopes.includes("admin")}
            />
          )}
        />
        <LifetimeFieldset register={form.register("lifetime")} />
        <Controller
          control={form.control}
          name="dryRunOnly"
          render={({ field }) => (
            <DryRunField
              id={id}
              checked={field.value}
              onChange={field.onChange}
            />
          )}
        />
      </FieldGroup>
      <FormAlert message={message} />
      <div className="flex flex-col gap-2 sm:flex-row-reverse">
        <Button type="submit" className="sm:flex-1" disabled={busy}>
          {isSubmitting && (
            <Loader2 aria-hidden="true" className="animate-spin" />
          )}
          {isSubmitting ? "Allowing…" : "Allow access"}
        </Button>
        <Button
          type="button"
          variant="secondary"
          className="sm:flex-1"
          disabled={busy}
          onClick={() => void refuse()}
        >
          {denying && <Loader2 aria-hidden="true" className="animate-spin" />}
          {denying ? "Denying…" : "Deny"}
        </Button>
      </div>
    </form>
  );
}

/** A viewer, or an account with no membership, may only deny (AC-22). */
function DenyOnly({
  session,
  onDone,
}: {
  session: Session;
  onDone: (redirect: string | null, approved: boolean) => void;
}) {
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [denying, setDenying] = useState(false);

  async function refuse() {
    setMessage(null);
    setDenying(true);
    try {
      const decision = await deny();
      onDone(decision.redirect_to, false);
    } catch (error) {
      setMessage(explain(error));
    } finally {
      setDenying(false);
    }
  }

  return (
    <div className="flex flex-col gap-4">
      <p className="text-body text-ink">
        You need the developer role to connect an agent.
        {session.role === null && " You have no role in this organization yet."}
      </p>
      <FormAlert message={message} />
      <Button
        type="button"
        variant="secondary"
        disabled={denying}
        onClick={() => void refuse()}
      >
        {denying && <Loader2 aria-hidden="true" className="animate-spin" />}
        {denying ? "Denying…" : "Deny"}
      </Button>
    </div>
  );
}

/** "Just now" starts a sentence; inside one it reads "just now". */
/** When the app registered, inside a sentence: "just now", "3 hours ago" or "on Dec 1, 10:00". */
function registeredText(at: string | null): string {
  if (!at) {
    return "never";
  }
  const text = whenText(at);
  return text === formatDate(at) ? `on ${text}` : text;
}
