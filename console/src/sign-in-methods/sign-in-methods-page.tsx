import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useEffect, useId, useState } from "react";
import { Controller, useForm } from "react-hook-form";

import type { SignInMethods } from "@orvano/management";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { hasRole, useRole } from "@/auth/roles";
import { AuthTabs } from "@/auth-email/auth-tabs";
import { PageHeader } from "@/components/page-header";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Label } from "@/components/ui/label";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { ProviderCard } from "./provider-card";
import {
  methodBodyOf,
  methodRows,
  methodValuesOf,
  saveSignInMethods,
  signInMethodsKey,
  useOAuthProvidersQuery,
  useSignInMethodsQuery,
  type MethodValues,
} from "./sign-in-methods";
import { Page } from "@/components/page";

const item = serviceNav.auth;

/**
 * `/console/project/auth/sign-in-methods/` (spec 0027, AC-19): the email methods and the sign up switch, saved
 * together, and one card each for Google and Apple (spec 0022's provider endpoints). A viewer sees every value with
 * the controls off.
 */
export function SignInMethodsPage() {
  const project = useGuardedProjectId();
  const canEdit = hasRole(useRole(), "developer");
  const providers = useOAuthProvidersQuery(project);

  return (
    <Page width="form">
      <PageHeader title={item.title} description={item.description} />
      <AuthTabs project={project} />
      {!canEdit && (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          You can read these settings. Developers and admins can change them.
        </p>
      )}
      <MethodsSection project={project} canEdit={canEdit} />
      {providers.isPending ? (
        <TableSkeleton label="Loading Google and Apple settings" />
      ) : providers.isError ? (
        <LoadError
          error={providers.error}
          retry={() => void providers.refetch()}
        />
      ) : (
        <div className="grid gap-6 lg:grid-cols-2">
          {providers.data.map((provider) => (
            <ProviderCard
              key={provider.provider}
              project={project}
              provider={provider}
              canEdit={canEdit}
            />
          ))}
        </div>
      )}
    </Page>
  );
}

function MethodsSection({
  project,
  canEdit,
}: {
  project: string;
  canEdit: boolean;
}) {
  const id = useId();
  const query = useSignInMethodsQuery(project);
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Email sign in"
      description="Which email methods your app's users may sign in with, and whether new users may sign up. Turning a method off ends no session."
    >
      {query.isPending ? (
        <TableSkeleton label="Loading sign in methods" />
      ) : query.isError ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : (
        <MethodsForm project={project} methods={query.data} canEdit={canEdit} />
      )}
    </SettingsSection>
  );
}

function MethodsForm({
  project,
  methods,
  canEdit,
}: {
  project: string;
  methods: SignInMethods;
  canEdit: boolean;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [status, setStatus] = useState("");
  const form = useForm<MethodValues>({
    defaultValues: methodValuesOf(methods),
  });
  const { isSubmitting, isDirty } = form.formState;

  useEffect(() => {
    if (!form.formState.isDirty) {
      form.reset(methodValuesOf(methods));
    }
  }, [methods, form]);

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setStatus("");
    try {
      const next = await saveSignInMethods(
        project,
        methodBodyOf(values, methods),
      );
      client.setQueryData(signInMethodsKey(project), next);
      form.reset(methodValuesOf(next));
      setStatus("Saved.");
    } catch (error) {
      setMessage(
        applyProblem(form, error, {
          password: "password",
          magic_link: "magic_link",
          passcode: "passcode",
          sign_up: "sign_up",
        }),
      );
    }
  });

  return (
    <form noValidate onSubmit={submit} className="flex flex-col gap-4">
      <fieldset disabled={!canEdit} className="flex flex-col gap-4">
        <legend className="sr-only">Sign in methods</legend>
        <ul className="flex flex-col divide-y divide-border rounded-md border border-border">
          {methodRows.map((row) => (
            <li key={row.name} className="flex items-start gap-3 p-3">
              <Controller
                control={form.control}
                name={row.name}
                render={({ field }) => (
                  <Checkbox
                    id={`${id}-${row.name}`}
                    ref={field.ref}
                    role="switch"
                    checked={field.value}
                    disabled={!canEdit}
                    onCheckedChange={(on) => {
                      field.onChange(on === true);
                      setStatus("");
                    }}
                    aria-describedby={`${id}-${row.name}-help`}
                    className="mt-0.5"
                  />
                )}
              />
              <div className="flex min-w-0 flex-col gap-0.5">
                <Label htmlFor={`${id}-${row.name}`} className="text-body">
                  {row.label}
                </Label>
                <p
                  id={`${id}-${row.name}-help`}
                  className="text-small text-ink-muted"
                >
                  {row.description}
                </p>
              </div>
            </li>
          ))}
        </ul>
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
