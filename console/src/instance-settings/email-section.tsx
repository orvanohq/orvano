import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useEffect, useId, useRef, useState } from "react";
import { Controller, useForm } from "react-hook-form";
import { z } from "zod";

import type { SmtpSettings } from "@orvano/management";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { useSession } from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Field, FieldError, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { forgetSetupChecks } from "@/setup-check/setup-check";

import {
  bodyOf,
  deleteSmtpSettings,
  saveSmtpSettings,
  securityOptions,
  sendSmtpTest,
  smtpSchema,
  smtpSettingsKey,
  useSmtpSettingsQuery,
  valuesOf,
  type SmtpValues,
} from "./smtp";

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
 * Instance settings, Email (spec 0017, AC-19): the one SMTP setting, a test send that shows the mail server's own
 * error, and removing the settings. Admins only; the page checks the role first.
 */
export function EmailSection() {
  const id = useId();
  const query = useSmtpSettingsQuery();

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Email"
      description="The SMTP server Orvano sends every email through: your apps' sign in links, passcodes, verification and password resets, plus console invites and console password resets."
    >
      {query.isPending ? (
        <TableSkeleton label="Loading SMTP settings" />
      ) : query.isError ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : (
        <SmtpForm settings={query.data} />
      )}
    </SettingsSection>
  );
}

function SmtpForm({ settings }: { settings: SmtpSettings }) {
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

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setSaved(false);
    // AC-2: the username and password are saved together, so clearing the username removes the password too.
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
      const next = await saveSmtpSettings(
        bodyOf(values, dirtyFields, settings.configured),
      );
      client.setQueryData(smtpSettingsKey, next);
      forgetSetupChecks(client);
      form.reset(valuesOf(next));
      setSaved(true);
    } catch (error) {
      setMessage(applyProblem(form, error, fields));
    }
  });

  const remove = async () => {
    setRemoveMessage(null);
    try {
      await deleteSmtpSettings();
      const empty: SmtpSettings = {
        configured: false,
        host: null,
        port: null,
        security: null,
        username: null,
        has_password: false,
        from_address: null,
        from_name: null,
        updated_at: null,
      };
      client.setQueryData(smtpSettingsKey, empty);
      forgetSetupChecks(client);
      form.reset(valuesOf(empty));
      setSaved(false);
    } catch (error) {
      setRemoveMessage(problemMessage(error));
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
        className="flex max-w-xl flex-col gap-3"
      >
        <div className="grid gap-3 sm:grid-cols-[minmax(0,1fr)_8rem]">
          <TextField
            label="Host"
            error={errors.host}
            errorId={err("host")}
            help={{ id: help("host"), text: "Like smtp.example.com." }}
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
                  aria-describedby={describe("security")}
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
            text: "Every email is sent from this address. Your SMTP server must allow it.",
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
            text: "Shown on the SMTP test email, console invites and console password resets. Your apps' auth emails use the project's name instead.",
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
          <Button
            type="submit"
            variant="secondary"
            disabled={isSubmitting || !isDirty}
          >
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

      <TestSend configured={settings.configured} unsaved={isDirty} />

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
            title="Remove SMTP settings?"
            description="The settings and the saved password are deleted. Auth emails cannot be sent until an admin saves settings again."
            action="Remove settings"
            destructive
            onConfirm={remove}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              removeButton.current?.focus();
            }}
          />
        </div>
      )}
    </div>
  );
}

const testSchema = z.object({
  to: z
    .string()
    .trim()
    .min(1, "Enter the address to send the test to.")
    .refine(
      (v) => /^[^\s@]+@[^\s@]+$/.test(v),
      "Enter an email address, like you@example.com.",
    ),
});

type TestValues = z.infer<typeof testSchema>;

type TestResult =
  | { kind: "sent"; to: string }
  | { kind: "failed"; detail: string; hint: string }
  | { kind: "problem"; message: FormMessage };

/**
 * "Send test email" (AC-3, AC-4): to the signed in account's email by default, through the saved settings only, so
 * it is off while nothing is saved or the form above has a change. A failure shows the mail server's own words.
 */
function TestSend({
  configured,
  unsaved,
}: {
  configured: boolean;
  unsaved: boolean;
}) {
  const id = useId();
  const email = useSession()?.account.email ?? "";
  const [result, setResult] = useState<TestResult | null>(null);
  const form = useForm<TestValues>({
    resolver: zodResolver(testSchema),
    defaultValues: { to: email },
  });
  const { errors, isSubmitting } = form.formState;
  const reason = !configured
    ? "Save the settings first."
    : unsaved
      ? "Save your changes first: the test uses the saved settings."
      : null;

  const submit = form.handleSubmit(async (values) => {
    setResult(null);
    try {
      const sent = await sendSmtpTest(values.to.trim());
      setResult({ kind: "sent", to: sent.to });
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "email.send_failed"
      ) {
        setResult({ kind: "failed", detail: error.detail, hint: error.hint });
        return;
      }
      const message = applyProblem(form, error, { to: "to" });
      if (message) {
        setResult({ kind: "problem", message });
      }
    }
  });

  return (
    <form
      noValidate
      onSubmit={submit}
      aria-labelledby={`${id}-title`}
      className="flex max-w-xl flex-col gap-3 border-t border-border pt-4"
    >
      <h3 id={`${id}-title`} className="text-body font-semibold text-ink">
        Send a test email
      </h3>
      <TextField label="Send to" error={errors.to} errorId={`${id}-to-error`}>
        <Input
          id={`${id}-to`}
          type="email"
          aria-invalid={errors.to ? true : undefined}
          aria-describedby={`${id}-to-error`}
          aria-required="true"
          autoComplete="email"
          {...form.register("to")}
        />
      </TextField>
      <div className="flex flex-wrap items-center gap-3">
        <Button
          type="submit"
          variant="secondary"
          disabled={isSubmitting || reason !== null}
          aria-describedby={reason ? `${id}-reason` : undefined}
        >
          {isSubmitting && (
            <Loader2 aria-hidden="true" className="animate-spin" />
          )}
          {isSubmitting ? "Sending…" : "Send test email"}
        </Button>
        {reason && (
          <span id={`${id}-reason`} className="text-small text-ink-muted">
            {reason}
          </span>
        )}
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
            <pre className="whitespace-pre-wrap break-words font-mono text-mono-small">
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
    </form>
  );
}

function problemMessage(error: unknown): FormMessage {
  if (error instanceof OrvanoApiError) {
    return { title: error.detail, body: error.hint };
  }
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  return { title: "Something went wrong", body: "Try again." };
}
