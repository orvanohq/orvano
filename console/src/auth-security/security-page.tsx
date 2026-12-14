import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useEffect, useId, useState } from "react";
import {
  Controller,
  useForm,
  type Path,
  type UseFormReturn,
} from "react-hook-form";

import type {
  SecuritySettings,
  UpdateSecuritySettingsRequest,
} from "@orvano/management";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { hasRole, useRole } from "@/auth/roles";
import { AuthTabs } from "@/auth-email/auth-tabs";
import { PageHeader } from "@/components/page-header";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FieldError } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import {
  bodyOf,
  limitRows,
  saveSecuritySettings,
  securitySchema,
  securitySettingsKey,
  useSecuritySettingsQuery,
  valuesOf,
  windowOptions,
  type SecurityValues,
} from "./security";
import { Page } from "@/components/page";

const item = serviceNav.auth;

// The server's field names, for its validation errors.
const fields: Record<string, Path<SecurityValues>> = {
  ...Object.fromEntries(
    limitRows.flatMap(({ name }) => [
      [`limits.${name}.max`, `limits.${name}.max`],
      [`limits.${name}.window_seconds`, `limits.${name}.window`],
    ]),
  ),
  "sign_in_lock.max_failures": "lock.max",
  "sign_in_lock.window_seconds": "lock.window",
  password_min_length: "minLength",
  breached_password_check: "breachCheck",
};

/**
 * `/console/project/auth/security/` (spec 0026, AC-17): the project's auth limits, the failed sign in lock and the
 * password rules. Developers and admins change them; a viewer sees every value with the controls off.
 */
export function SecurityPage() {
  const project = useGuardedProjectId();
  const id = useId();
  const query = useSecuritySettingsQuery(project);

  return (
    <Page width="form">
      <PageHeader title={item.title} description={item.description} />
      <AuthTabs project={project} />
      <SettingsSection
        id={`${id}-title`}
        title="Security"
        description="Limits on how often one address or one email may try to sign in, sign up or get an email, the lock after failed sign ins, and the rules for new passwords. Each starts at the instance default."
      >
        {query.isPending ? (
          <TableSkeleton label="Loading security settings" />
        ) : query.isError ? (
          <LoadError error={query.error} retry={() => void query.refetch()} />
        ) : (
          <SecurityForm project={project} settings={query.data} />
        )}
      </SettingsSection>
    </Page>
  );
}

type Reset =
  | { kind: "limit"; name: (typeof limitRows)[number]["name"] }
  | { kind: "lock" }
  | { kind: "minLength" }
  | { kind: "breachCheck" };

function resetBody(reset: Reset): UpdateSecuritySettingsRequest {
  switch (reset.kind) {
    case "limit":
      return { limits: { [reset.name]: null } };
    case "lock":
      return { sign_in_lock: null };
    case "minLength":
      return { password_min_length: null };
    case "breachCheck":
      return { breached_password_check: null };
  }
}

function firstFieldOf(reset: Reset): Path<SecurityValues> {
  switch (reset.kind) {
    case "limit":
      return `limits.${reset.name}.max`;
    case "lock":
      return "lock.max";
    case "minLength":
      return "minLength";
    case "breachCheck":
      return "breachCheck";
  }
}

function SecurityForm({
  project,
  settings,
}: {
  project: string;
  settings: SecuritySettings;
}) {
  const id = useId();
  const client = useQueryClient();
  const canEdit = hasRole(useRole(), "developer");
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [status, setStatus] = useState("");
  const [busyReset, setBusyReset] = useState<string | null>(null);
  const form = useForm<SecurityValues>({
    resolver: zodResolver(securitySchema),
    defaultValues: valuesOf(settings),
  });
  const { errors, isSubmitting, isDirty } = form.formState;

  useEffect(() => {
    if (!form.formState.isDirty) {
      form.reset(valuesOf(settings));
    }
  }, [settings, form]);

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setStatus("");
    try {
      const next = await saveSecuritySettings(
        project,
        bodyOf(values, settings),
      );
      client.setQueryData(securitySettingsKey(project), next);
      form.reset(valuesOf(next));
      setStatus("Saved.");
    } catch (error) {
      setMessage(applyProblem(form, error, fields));
    }
  });

  const reset = async (target: Reset, label: string) => {
    setMessage(null);
    setStatus("");
    setBusyReset(label);
    try {
      const next = await saveSecuritySettings(project, resetBody(target));
      client.setQueryData(securitySettingsKey(project), next);
      const fresh = valuesOf(next);
      // Only the reset row takes the new value; other unsaved edits stay.
      switch (target.kind) {
        case "limit":
          form.resetField(`limits.${target.name}.max`, {
            defaultValue: fresh.limits[target.name].max,
          });
          form.resetField(`limits.${target.name}.window`, {
            defaultValue: fresh.limits[target.name].window,
          });
          break;
        case "lock":
          form.resetField("lock.max", { defaultValue: fresh.lock.max });
          form.resetField("lock.window", { defaultValue: fresh.lock.window });
          break;
        case "minLength":
          form.resetField("minLength", { defaultValue: fresh.minLength });
          break;
        case "breachCheck":
          form.resetField("breachCheck", { defaultValue: fresh.breachCheck });
          break;
      }
      setStatus(`${label} is back to the instance default.`);
      // The Reset button turns off at the default, which would drop focus to
      // the page; keep the keyboard user in the row they reset (WCAG 2.4.3).
      form.setFocus(firstFieldOf(target));
    } catch (error) {
      setMessage(applyProblem(form, error, {}));
    } finally {
      setBusyReset(null);
    }
  };

  const resetButton = (target: Reset, label: string, isDefault: boolean) => (
    <Button
      type="button"
      variant="ghost"
      size="sm"
      disabled={!canEdit || isDefault || busyReset !== null}
      onClick={() => void reset(target, label)}
      aria-label={`Reset ${label} to the default`}
    >
      {busyReset === label && (
        <Loader2 aria-hidden="true" className="animate-spin" />
      )}
      Reset
    </Button>
  );

  return (
    <form noValidate onSubmit={submit} className="flex flex-col gap-6">
      {!canEdit && (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          You can read these settings. Developers and admins can change them.
        </p>
      )}
      <fieldset disabled={!canEdit} className="flex flex-col gap-6">
        <div className="flex flex-col gap-3">
          <h3 className="text-h3 text-ink">Limits</h3>
          <p className="text-small text-ink-muted">
            A request over a limit is refused with 429 and a Retry-After, before
            any password is checked or email sent. Counts start fresh when a
            limit changes.
          </p>
          <ul className="flex flex-col divide-y divide-border rounded-md border border-border">
            {limitRows.map((row) => (
              <li
                key={row.name}
                className="grid gap-3 p-3 md:grid-cols-[minmax(0,1fr)_7rem_10rem_auto_auto] md:items-start"
              >
                <div className="flex min-w-0 flex-col gap-0.5">
                  <span
                    id={`${id}-${row.name}-label`}
                    className="text-body font-medium text-ink"
                  >
                    {row.label}
                  </span>
                  <span
                    id={`${id}-${row.name}-counts`}
                    className="text-small text-ink-muted"
                  >
                    {row.counts}
                  </span>
                </div>
                <CountField
                  form={form}
                  name={`limits.${row.name}.max`}
                  id={`${id}-${row.name}-max`}
                  label={`${row.label}: requests`}
                  visibleLabel="Requests"
                  error={errors.limits?.[row.name]?.max?.message}
                />
                <WindowField
                  form={form}
                  name={`limits.${row.name}.window`}
                  id={`${id}-${row.name}-window`}
                  label={`${row.label}: window`}
                  saved={settings.limits[row.name].window_seconds}
                />
                <DefaultBadge
                  isDefault={settings.limits[row.name].is_default}
                />
                {resetButton(
                  { kind: "limit", name: row.name },
                  row.label,
                  settings.limits[row.name].is_default,
                )}
              </li>
            ))}
          </ul>
        </div>

        <div className="flex flex-col gap-3">
          <h3 className="text-h3 text-ink">Failed sign in lock</h3>
          <div className="grid gap-3 rounded-md border border-border p-3 md:grid-cols-[minmax(0,1fr)_7rem_10rem_auto_auto] md:items-start">
            <p className="text-small text-ink-muted">
              After this many wrong passwords for one email, password sign in
              for that email is locked until the window ends. Console accounts
              keep the instance lock.
            </p>
            <CountField
              form={form}
              name="lock.max"
              id={`${id}-lock-max`}
              label="Failed sign ins before the lock"
              visibleLabel="Failures"
              error={errors.lock?.max?.message}
            />
            <WindowField
              form={form}
              name="lock.window"
              id={`${id}-lock-window`}
              label="Lock window"
              saved={settings.sign_in_lock.window_seconds}
            />
            <DefaultBadge isDefault={settings.sign_in_lock.is_default} />
            {resetButton(
              { kind: "lock" },
              "The failed sign in lock",
              settings.sign_in_lock.is_default,
            )}
          </div>
        </div>

        <div className="flex flex-col gap-3">
          <h3 className="text-h3 text-ink">Password rules</h3>
          <div className="flex flex-col divide-y divide-border rounded-md border border-border">
            <div className="grid gap-3 p-3 md:grid-cols-[minmax(0,1fr)_7rem_auto_auto] md:items-start">
              <p className="text-small text-ink-muted">
                New passwords need at least this many characters, from 8 to 64.
                Passwords set before a change keep working.
              </p>
              <CountField
                form={form}
                name="minLength"
                id={`${id}-min-length`}
                label="Minimum password length"
                visibleLabel="Characters"
                error={errors.minLength?.message}
              />
              <DefaultBadge
                isDefault={settings.password_min_length.is_default}
              />
              {resetButton(
                { kind: "minLength" },
                "The minimum password length",
                settings.password_min_length.is_default,
              )}
            </div>
            <div className="grid gap-3 p-3 md:grid-cols-[minmax(0,1fr)_auto_auto] md:items-start">
              <div className="flex flex-col gap-1">
                <Controller
                  control={form.control}
                  name="breachCheck"
                  render={({ field }) => (
                    <div className="flex items-start gap-2">
                      <Checkbox
                        id={`${id}-breach`}
                        ref={field.ref}
                        checked={field.value}
                        onCheckedChange={(on) => {
                          field.onChange(on === true);
                          setStatus("");
                        }}
                        aria-describedby={`${id}-breach-help`}
                        className="mt-0.5"
                      />
                      <Label
                        htmlFor={`${id}-breach`}
                        className="text-body font-normal"
                      >
                        Refuse passwords found in known data breaches
                      </Label>
                    </div>
                  )}
                />
                <p
                  id={`${id}-breach-help`}
                  className="text-small text-ink-muted"
                >
                  {settings.breached_password_check.available
                    ? "Checked with Pwned Passwords when a password is set; only the first five characters of its hash leave the server."
                    : "The breached password check is off for this instance, so this setting has no effect until the instance turns it on (ORVANO_BREACHED_PASSWORD_CHECK)."}
                </p>
              </div>
              <DefaultBadge
                isDefault={settings.breached_password_check.is_default}
              />
              {resetButton(
                { kind: "breachCheck" },
                "The breached password check",
                settings.breached_password_check.is_default,
              )}
            </div>
          </div>
        </div>

        <FormAlert message={message} />
        <div className="flex items-center gap-3">
          <Button type="submit" disabled={!canEdit || isSubmitting || !isDirty}>
            {isSubmitting && (
              <Loader2 aria-hidden="true" className="animate-spin" />
            )}
            Save
          </Button>
          <span role="status" className="text-small text-ink-muted">
            {status}
          </span>
        </div>
      </fieldset>
    </form>
  );
}

function DefaultBadge({ isDefault }: { isDefault: boolean }) {
  return (
    <span className="md:pt-2">
      <Badge variant={isDefault ? "neutral" : "brand"}>
        {isDefault ? "Default" : "Changed"}
      </Badge>
    </span>
  );
}

function CountField({
  form,
  name,
  id,
  label,
  visibleLabel,
  error,
}: {
  form: UseFormReturn<SecurityValues>;
  name: Path<SecurityValues>;
  id: string;
  label: string;
  visibleLabel: string;
  error: string | undefined;
}) {
  return (
    <div className="flex flex-col gap-1">
      <Label htmlFor={id} className="text-small text-ink-muted md:sr-only">
        {visibleLabel}
      </Label>
      <Input
        id={id}
        inputMode="numeric"
        autoComplete="off"
        aria-label={label}
        aria-invalid={error ? true : undefined}
        aria-describedby={`${id}-error`}
        {...form.register(name)}
      />
      <FieldError id={`${id}-error`}>{error}</FieldError>
    </div>
  );
}

function WindowField({
  form,
  name,
  id,
  label,
  saved,
}: {
  form: UseFormReturn<SecurityValues>;
  name: Path<SecurityValues>;
  id: string;
  label: string;
  saved: number;
}) {
  return (
    <div className="flex flex-col gap-1">
      <Label htmlFor={id} className="text-small text-ink-muted md:sr-only">
        Window
      </Label>
      <Controller
        control={form.control}
        name={name}
        render={({ field, fieldState }) => (
          <>
            <Select
              value={String(field.value)}
              onValueChange={field.onChange}
              disabled={field.disabled}
            >
              <SelectTrigger
                id={id}
                ref={field.ref}
                className="w-full"
                aria-label={label}
                aria-invalid={fieldState.error ? true : undefined}
                aria-describedby={`${id}-error`}
              >
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                {windowOptions(saved).map((option) => (
                  <SelectItem
                    key={option.seconds}
                    value={String(option.seconds)}
                  >
                    {option.label}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
            <FieldError id={`${id}-error`}>
              {fieldState.error?.message}
            </FieldError>
          </>
        )}
      />
    </div>
  );
}
