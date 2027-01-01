import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Info, Loader2 } from "lucide-react";
import { useEffect, useId, useRef, useState } from "react";
import { Controller, useForm } from "react-hook-form";

import type { SmtpSettings } from "@orvano/management";
import { OrvanoApiError } from "orvano";

import {
  authTemplatesKey,
  useAuthTemplatesQuery,
} from "@/auth-email/templates";
import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { hasRole, useRole } from "@/auth/roles";
import { useSession } from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import {
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import {
  bodyOf,
  securityOptions,
  smtpSchema,
  valuesOf,
  type SmtpValues,
} from "@/instance-settings/smtp";
import { problemOf } from "@/members/action-alert";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";

import {
  deleteProjectSmtp,
  emptySmtpSettings,
  projectSmtpKey,
  saveProjectSmtp,
  sendProjectSmtpTest,
  useProjectSmtpQuery,
} from "./project-smtp";

// The server's snake_case field names, for its validation errors.
const fields = {
  host: "host",
  port: "port",
  security: "security",
  username: "username",
  password: "password",
  from_address: "fromAddress",
  from_name: "fromName",
} as const;

/**
 * Email, SMTP (spec 0054, AC-21, AC-27): the project's own SMTP server, which then sends both its auth emails and its
 * sends in place of the instance's. Admins save, test and remove it; developers and viewers read it.
 */
export function ProjectSmtpTab({ project }: { project: string }) {
  const id = useId();
  const query = useProjectSmtpQuery(project);
  const isAdmin = hasRole(useRole(), "admin");

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Project SMTP"
      description="The SMTP server this project's emails go through: its auth emails and every send. Without one, the instance's settings are used."
    >
      {query.isPending ? (
        <TableSkeleton label="Loading SMTP settings" />
      ) : query.isError ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : (
        <div className="flex flex-col gap-6">
          <WhichSettings project={project} settings={query.data} />
          {isAdmin ? (
            <SmtpForm project={project} settings={query.data} />
          ) : (
            <ReadOnlySettings settings={query.data} />
          )}
        </div>
      )}
    </SettingsSection>
  );
}

/**
 * The line on which settings send this project's email (AC-22): the project's own, else the instance's when it has
 * some (`auth_template.list`'s `smtp_configured` means either exists), else none.
 */
function WhichSettings({
  project,
  settings,
}: {
  project: string;
  settings: SmtpSettings;
}) {
  const isAdmin = hasRole(useRole(), "admin");
  const templates = useAuthTemplatesQuery(project);
  const either = templates.data?.smtp_configured;
  const text = settings.configured
    ? "This project's own settings below send its email. The instance's settings are not used for it."
    : either === undefined
      ? null
      : either
        ? `This project has no settings of its own, so the instance's settings send its email.${isAdmin ? " Save settings here to use another server." : ""}`
        : "Neither this project nor the instance has SMTP settings, so this project cannot send email yet.";
  if (text === null) {
    return templates.isError ? (
      <LoadError
        compact
        error={templates.error}
        retry={() => void templates.refetch()}
      />
    ) : null;
  }
  return (
    <div
      role="note"
      className={
        !settings.configured && either === false
          ? "flex items-start gap-2 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
          : "flex items-start gap-2 rounded-md border border-border bg-surface-subtle p-3 text-small text-ink"
      }
    >
      <Info aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
      <p>{text}</p>
    </div>
  );
}

/** The saved settings for a developer or viewer, with no controls. */
function ReadOnlySettings({ settings }: { settings: SmtpSettings }) {
  const security = securityOptions.find((o) => o.value === settings.security);
  return (
    <div className="flex flex-col gap-3">
      {settings.configured ? (
        <dl className="grid max-w-xl grid-cols-[max-content_minmax(0,1fr)] gap-x-4 gap-y-2 text-body">
          <dt className="text-ink-muted">Host</dt>
          <dd className="font-mono text-mono-small break-all text-ink">
            {settings.host}
          </dd>
          <dt className="text-ink-muted">Port</dt>
          <dd className="text-ink tabular-nums">{settings.port}</dd>
          <dt className="text-ink-muted">Security</dt>
          <dd className="text-ink">{security?.label ?? settings.security}</dd>
          <dt className="text-ink-muted">Username</dt>
          <dd className="break-all text-ink">{settings.username ?? "None"}</dd>
          <dt className="text-ink-muted">Password</dt>
          <dd className="text-ink">
            {settings.has_password ? "Saved" : "None"}
          </dd>
          <dt className="text-ink-muted">From address</dt>
          <dd className="break-all text-ink">{settings.from_address}</dd>
          <dt className="text-ink-muted">From name</dt>
          <dd className="text-ink">
            {settings.from_name ?? "The project's name"}
          </dd>
        </dl>
      ) : (
        <p className="text-body text-ink-muted">
          This project has no SMTP settings of its own.
        </p>
      )}
      <p className="text-small text-ink-muted">
        Only admins can change the project&apos;s SMTP settings.
      </p>
    </div>
  );
}

function SmtpForm({
  project,
  settings,
}: {
  project: string;
  settings: SmtpSettings;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [saved, setSaved] = useState(false);
  const [confirmRemove, setConfirmRemove] = useState(false);
  const [removeMessage, setRemoveMessage] = useState<FormMessage | null>(null);
  const removeButton = useRef<HTMLButtonElement>(null);
  const form = useForm<SmtpValues>({
    resolver: zodResolver(smtpSchema),
    defaultValues: valuesOf(settings),
  });
  const { errors, isSubmitting, isDirty, dirtyFields } = form.formState;

  useEffect(() => {
    if (!form.formState.isDirty) {
      form.reset(valuesOf(settings));
    }
  }, [settings, form]);

  // Whether the auth email flows are on follows the settings (AC-22), so the templates list is read again too.
  const changed = async (next: SmtpSettings) => {
    client.setQueryData(projectSmtpKey(project), next);
    await client.invalidateQueries({ queryKey: authTemplatesKey(project) });
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setSaved(false);
    // Spec 0017, AC-2: the username and password are saved together, so clearing the username removes both.
    if (
      values.username === "" &&
      settings.has_password &&
      !values.removePassword
    ) {
      form.setError("username", {
        type: "pair",
        message:
          "The username and password go together. Tick “Remove saved password” to remove both.",
      });
      form.setFocus("username");
      return;
    }
    try {
      const next = await saveProjectSmtp(
        project,
        bodyOf(values, dirtyFields, settings.configured),
      );
      form.reset(valuesOf(next));
      await changed(next);
      setSaved(true);
    } catch (error) {
      setMessage(applyProblem(form, error, fields));
    }
  });

  const remove = async () => {
    setRemoveMessage(null);
    try {
      await deleteProjectSmtp(project);
      form.reset(valuesOf(emptySmtpSettings));
      await changed(emptySmtpSettings);
      setSaved(false);
    } catch (error) {
      setRemoveMessage(problemOf(error));
    }
  };

  const help = (field: string) => `${id}-${field}-help`;
  const err = (field: string) => `${id}-${field}-error`;
  const describe = (field: string, hasHelp = false) =>
    [hasHelp ? help(field) : null, err(field)].filter(Boolean).join(" ");

  return (
    <div className="flex flex-col gap-6">
      <form
        noValidate
        onSubmit={submit}
        aria-label="Project SMTP settings"
        className="flex max-w-xl flex-col gap-3"
      >
        <div className="grid gap-3 sm:grid-cols-[minmax(0,1fr)_8rem]">
          <TextField
            label="Host"
            error={errors.host}
            errorId={err("host")}
            help={{
              id: help("host"),
              text: "Like smtp.example.com. A host that resolves to a private address is refused.",
            }}
          >
            <Input
              id={`${id}-host`}
              aria-invalid={errors.host ? true : undefined}
              aria-describedby={describe("host", true)}
              aria-required="true"
              autoComplete="off"
              spellCheck={false}
              {...form.register("host", { onChange: () => setSaved(false) })}
            />
          </TextField>
          <TextField label="Port" error={errors.port} errorId={err("port")}>
            <Input
              id={`${id}-port`}
              inputMode="numeric"
              placeholder="587"
              aria-invalid={errors.port ? true : undefined}
              aria-describedby={describe("port")}
              aria-required="true"
              autoComplete="off"
              {...form.register("port", { onChange: () => setSaved(false) })}
            />
          </TextField>
        </div>
        <Field data-invalid={errors.security ? true : undefined}>
          <FieldLabel htmlFor={`${id}-security`}>Security</FieldLabel>
          <Controller
            control={form.control}
            name="security"
            render={({ field }) => (
              <Select
                value={field.value}
                onValueChange={(value) => {
                  field.onChange(value);
                  setSaved(false);
                }}
              >
                <SelectTrigger
                  id={`${id}-security`}
                  ref={field.ref}
                  className="w-full"
                  aria-invalid={errors.security ? true : undefined}
                  aria-describedby={describe("security", true)}
                >
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {securityOptions.map((option) => (
                    <SelectItem key={option.value} value={option.value}>
                      {option.label}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            )}
          />
          <FieldDescription id={help("security")}>
            STARTTLS or TLS. None is refused, unless this server allows a local
            mail catcher.
          </FieldDescription>
          <FieldError id={err("security")}>
            {errors.security?.message}
          </FieldError>
        </Field>
        <TextField
          label="Username"
          error={errors.username}
          errorId={err("username")}
          help={{
            id: help("username"),
            text: "Leave blank if your server needs no sign in.",
          }}
        >
          <Input
            id={`${id}-username`}
            aria-invalid={errors.username ? true : undefined}
            aria-describedby={describe("username", true)}
            autoComplete="off"
            spellCheck={false}
            {...form.register("username", { onChange: () => setSaved(false) })}
          />
        </TextField>
        <TextField
          label="Password"
          error={errors.password}
          errorId={err("password")}
          help={
            settings.has_password
              ? {
                  id: help("password"),
                  text: "A password is saved. It is never shown; type a new one to replace it.",
                }
              : undefined
          }
        >
          <Input
            id={`${id}-password`}
            type="password"
            placeholder={
              settings.has_password
                ? "Saved. Leave blank to keep it."
                : undefined
            }
            aria-invalid={errors.password ? true : undefined}
            aria-describedby={describe("password", settings.has_password)}
            autoComplete="new-password"
            {...form.register("password", {
              onChange: (event: { target: { value: string } }) => {
                // A new password replaces the saved one, so it cancels "Remove saved password".
                if (event.target.value !== "") {
                  form.setValue("removePassword", false, { shouldDirty: true });
                }
                setSaved(false);
              },
            })}
          />
        </TextField>
        {settings.has_password && (
          <Controller
            control={form.control}
            name="removePassword"
            render={({ field }) => (
              <div className="flex items-start gap-2">
                <Checkbox
                  id={`${id}-remove-password`}
                  checked={field.value}
                  onCheckedChange={(on) => {
                    field.onChange(on === true);
                    if (on === true) {
                      form.setValue("password", "");
                    }
                    setSaved(false);
                  }}
                  className="mt-0.5"
                />
                <Label
                  htmlFor={`${id}-remove-password`}
                  className="text-small font-normal"
                >
                  Remove saved password
                </Label>
              </div>
            )}
          />
        )}
        <TextField
          label="From address"
          error={errors.fromAddress}
          errorId={err("fromAddress")}
          help={{
            id: help("fromAddress"),
            text: "This project's emails are sent from this address. Your SMTP server must allow it.",
          }}
        >
          <Input
            id={`${id}-fromAddress`}
            type="email"
            aria-invalid={errors.fromAddress ? true : undefined}
            aria-describedby={describe("fromAddress", true)}
            aria-required="true"
            autoComplete="off"
            spellCheck={false}
            {...form.register("fromAddress", {
              onChange: () => setSaved(false),
            })}
          />
        </TextField>
        <TextField
          label="From name"
          error={errors.fromName}
          errorId={err("fromName")}
          help={{
            id: help("fromName"),
            text: "The sender name your users see. Leave blank to use the project's name.",
          }}
        >
          <Input
            id={`${id}-fromName`}
            aria-invalid={errors.fromName ? true : undefined}
            aria-describedby={describe("fromName", true)}
            autoComplete="off"
            {...form.register("fromName", { onChange: () => setSaved(false) })}
          />
        </TextField>
        <FormAlert message={message} />
        <div className="flex items-center gap-3">
          <Button type="submit" disabled={isSubmitting || !isDirty}>
            {isSubmitting && (
              <Loader2 aria-hidden="true" className="animate-spin" />
            )}
            Save
          </Button>
          <span role="status" className="text-small text-ink-muted">
            {saved ? "Saved." : ""}
          </span>
        </div>
      </form>

      <TestSend
        project={project}
        configured={settings.configured}
        unsaved={isDirty}
      />

      {settings.configured && (
        <div className="flex flex-col items-start gap-2 border-t border-border pt-4">
          <Button
            ref={removeButton}
            variant="destructive"
            onClick={() => setConfirmRemove(true)}
          >
            Remove SMTP settings
          </Button>
          <FormAlert message={removeMessage} />
          <ConfirmDialog
            open={confirmRemove}
            onOpenChange={setConfirmRemove}
            title="Remove this project's SMTP settings?"
            description="The settings and the saved password are deleted. This project's emails then go through the instance's settings, or stop when the instance has none."
            action="Remove settings"
            destructive
            onConfirm={remove}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              // The button is gone once the settings are: focus the first field instead.
              if (removeButton.current?.isConnected) {
                removeButton.current.focus();
              } else {
                form.setFocus("host");
              }
            }}
          />
        </div>
      )}
    </div>
  );
}

type TestResult =
  | { kind: "sent"; to: string }
  | { kind: "failed"; detail: string; hint: string }
  | { kind: "problem"; message: FormMessage };

/**
 * "Send test email" (AC-21): through the saved project settings to your own account email, so it is off while nothing
 * is saved or the form above has a change. A failure shows the mail server's own words.
 */
function TestSend({
  project,
  configured,
  unsaved,
}: {
  project: string;
  configured: boolean;
  unsaved: boolean;
}) {
  const id = useId();
  const email = useSession()?.account.email ?? "";
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<TestResult | null>(null);
  const reason = !configured
    ? "Save the settings first."
    : unsaved
      ? "Save your changes first: the test uses the saved settings."
      : null;

  const test = async () => {
    setResult(null);
    setBusy(true);
    try {
      const sent = await sendProjectSmtpTest(project);
      setResult({ kind: "sent", to: sent.to });
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        (error.code === "email.send_failed" ||
          error.code === "email.smtp_failed")
      ) {
        setResult({ kind: "failed", detail: error.detail, hint: error.hint });
      } else {
        const p = problemOf(error);
        setResult({
          kind: "problem",
          message: { title: p.title, body: p.body },
        });
      }
    } finally {
      setBusy(false);
    }
  };

  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex max-w-xl flex-col gap-3 border-t border-border pt-4"
    >
      <h3 id={`${id}-title`} className="text-body font-semibold text-ink">
        Send a test email
      </h3>
      <div className="flex flex-wrap items-center gap-3">
        <Button
          type="button"
          variant="secondary"
          disabled={busy || reason !== null}
          aria-describedby={`${id}-to`}
          onClick={() => void test()}
        >
          {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
          {busy ? "Sending…" : "Send test email"}
        </Button>
        <span id={`${id}-to`} className="text-small text-ink-muted">
          {reason ?? `To your account email, ${email}`}
        </span>
      </div>
      <p role="status" className="text-small text-ink empty:sr-only">
        {result?.kind === "sent"
          ? `Sent. The mail server accepted the test email to ${result.to}.`
          : ""}
      </p>
      <div role="alert" className="empty:sr-only">
        {result?.kind === "failed" && (
          <div className="flex flex-col gap-2 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
            <p className="font-semibold">The test email could not be sent</p>
            <pre className="font-mono text-mono-small break-words whitespace-pre-wrap">
              {result.detail}
            </pre>
            {result.hint && <p>{result.hint}</p>}
          </div>
        )}
        {result?.kind === "problem" && (
          <div className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
            <p className="font-semibold">{result.message.title}</p>
            <div>{result.message.body}</div>
          </div>
        )}
      </div>
    </section>
  );
}
