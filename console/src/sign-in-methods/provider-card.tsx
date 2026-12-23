import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useEffect, useId, useState, type ReactNode } from "react";
import { Controller, useForm } from "react-hook-form";

import type { OAuthProvider } from "@orvano/management";

import {
  applyProblem,
  baseField,
  fieldsOf,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { CopyButton } from "@/components/copy-button";
import { Badge } from "@/components/ui/badge";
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
import { Textarea } from "@/components/ui/textarea";
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { SettingsSection } from "@/project-settings/settings-section";
import { useReturnFocus } from "@/users/return-focus";

import {
  deleteOAuthProvider,
  oauthProvidersKey,
  providerBodyOf,
  providerFields,
  providerValuesOf,
  saveOAuthProvider,
  type ProviderValues,
} from "./sign-in-methods";

const words = {
  google: {
    name: "Google",
    description:
      "Sign in with a Google account, through an OAuth client from Google Cloud.",
    clientId: "Client ID",
    callbackHelp:
      "Add this address to the OAuth client's authorized redirect URIs in Google Cloud.",
  },
  apple: {
    name: "Apple",
    description:
      "Sign in with Apple, through a Services ID and a key from your Apple developer account.",
    clientId: "Services ID",
    callbackHelp:
      "Add this address to the Services ID's return URLs in your Apple developer account.",
  },
} as const;

/** A provider's state in words (spec 0027, AC-19): Not set up, On or Off. */
function ProviderStatus({ provider }: { provider: OAuthProvider }) {
  if (!provider.configured) {
    return <Badge variant="neutral">Not set up</Badge>;
  }
  return provider.enabled ? (
    <Badge variant="success" dot>
      On
    </Badge>
  ) : (
    <Badge variant="warning" dot>
      Off
    </Badge>
  );
}

/**
 * One Google or Apple card (spec 0027, AC-19, on spec 0022's endpoints): the switch, the IDs, the secret or private
 * key as a write only field that says when one is saved, the native client IDs, the callback URL to copy, Save
 * (only what changed) and Remove (asked first). The server's field errors land on their fields.
 */
export function ProviderCard({
  project,
  provider,
  canEdit,
}: {
  project: string;
  provider: OAuthProvider;
  canEdit: boolean;
}) {
  const id = useId();
  const client = useQueryClient();
  const text = provider.provider === "apple" ? words.apple : words.google;
  const isApple = provider.provider === "apple";
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [status, setStatus] = useState("");
  const [confirmRemove, setConfirmRemove] = useState(false);
  const focus = useReturnFocus(() => document.getElementById(`${id}-clientId`));
  const form = useForm<ProviderValues>({
    defaultValues: providerValuesOf(provider),
  });
  const { errors, isSubmitting, isDirty } = form.formState;

  useEffect(() => {
    if (!form.formState.isDirty) {
      form.reset(providerValuesOf(provider));
    }
  }, [provider, form]);

  const replace = (next: OAuthProvider) =>
    client.setQueryData<OAuthProvider[]>(oauthProvidersKey(project), (list) =>
      list?.map((p) => (p.provider === next.provider ? next : p)),
    );

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setProblem(null);
    setStatus("");
    const body = providerBodyOf(values, provider);
    if (Object.keys(body).length === 0) {
      form.reset(providerValuesOf(provider));
      setStatus("Nothing changed.");
      return;
    }
    try {
      const next = await saveOAuthProvider(project, provider.provider, body);
      replace(next);
      form.reset(providerValuesOf(next));
      setStatus("Saved.");
    } catch (error) {
      setMessage(
        applyProblem(
          form,
          error,
          fieldsOf<ProviderValues>(
            error,
            (field) => providerFields[baseField(field)],
          ),
        ),
      );
    }
  });

  const remove = async () => {
    setMessage(null);
    setProblem(null);
    setStatus("");
    try {
      await deleteOAuthProvider(project, provider.provider);
      await client.invalidateQueries({ queryKey: oauthProvidersKey(project) });
      const fresh = client
        .getQueryData<OAuthProvider[]>(oauthProvidersKey(project))
        ?.find((p) => p.provider === provider.provider);
      if (fresh) {
        form.reset(providerValuesOf(fresh));
      }
      setStatus(`${text.name} sign in was removed.`);
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  const help = (name: string) => `${id}-${name}-help`;
  const err = (name: string) => `${id}-${name}-error`;

  const textField = (
    name: "clientId" | "teamId" | "keyId",
    label: string,
    hint?: string,
  ) => (
    <Field data-invalid={errors[name] ? true : undefined}>
      <FieldLabel htmlFor={`${id}-${name}`}>{label}</FieldLabel>
      <Input
        id={`${id}-${name}`}
        autoComplete="off"
        spellCheck={false}
        className="font-mono"
        aria-invalid={errors[name] ? true : undefined}
        aria-describedby={[hint ? help(name) : null, err(name)]
          .filter(Boolean)
          .join(" ")}
        {...form.register(name, { onChange: () => setStatus("") })}
      />
      {hint && <FieldDescription id={help(name)}>{hint}</FieldDescription>}
      <FieldError id={err(name)}>{errors[name]?.message}</FieldError>
    </Field>
  );

  const secretHelp = (what: string, where: string): ReactNode =>
    provider.has_secret
      ? `A ${what} is saved. It is never shown; enter a new one to replace it.`
      : `Paste the ${what} from ${where}. It is never shown again after a save.`;

  return (
    <SettingsSection
      id={`${id}-title`}
      title={text.name}
      description={text.description}
      actions={<ProviderStatus provider={provider} />}
    >
      <form noValidate onSubmit={submit} className="flex flex-col gap-4">
        <fieldset disabled={!canEdit} className="flex flex-col gap-4">
          <legend className="sr-only">{text.name} settings</legend>
          <Controller
            control={form.control}
            name="enabled"
            render={({ field }) => (
              <div className="flex items-start gap-2">
                <Checkbox
                  id={`${id}-enabled`}
                  ref={field.ref}
                  role="switch"
                  checked={field.value}
                  disabled={!canEdit}
                  onCheckedChange={(on) => {
                    field.onChange(on === true);
                    setStatus("");
                  }}
                  aria-describedby={err("enabled")}
                  className="mt-0.5"
                />
                <div className="flex flex-col gap-0.5">
                  <Label htmlFor={`${id}-enabled`} className="text-body">
                    {`${text.name} sign in is on`}
                  </Label>
                  <FieldError id={err("enabled")}>
                    {errors.enabled?.message}
                  </FieldError>
                </div>
              </div>
            )}
          />
          {textField("clientId", text.clientId)}
          {isApple ? (
            <>
              {textField("teamId", "Team ID", "10 capital letters or digits.")}
              {textField("keyId", "Key ID", "10 capital letters or digits.")}
              <Field data-invalid={errors.privateKey ? true : undefined}>
                <FieldLabel htmlFor={`${id}-privateKey`}>
                  Private key
                </FieldLabel>
                <Textarea
                  id={`${id}-privateKey`}
                  autoComplete="off"
                  spellCheck={false}
                  placeholder={
                    provider.has_secret
                      ? "Saved. Leave blank to keep it."
                      : "-----BEGIN PRIVATE KEY-----"
                  }
                  className="font-mono text-small"
                  aria-invalid={errors.privateKey ? true : undefined}
                  aria-describedby={`${help("privateKey")} ${err("privateKey")}`}
                  {...form.register("privateKey", {
                    onChange: () => setStatus(""),
                  })}
                />
                <FieldDescription id={help("privateKey")}>
                  {secretHelp(
                    "private key",
                    "the .p8 file of your Sign in with Apple key",
                  )}
                </FieldDescription>
                <FieldError id={err("privateKey")}>
                  {errors.privateKey?.message}
                </FieldError>
              </Field>
            </>
          ) : (
            <Field data-invalid={errors.clientSecret ? true : undefined}>
              <FieldLabel htmlFor={`${id}-clientSecret`}>
                Client secret
              </FieldLabel>
              <Input
                id={`${id}-clientSecret`}
                type="password"
                autoComplete="new-password"
                placeholder={
                  provider.has_secret
                    ? "Saved. Leave blank to keep it."
                    : undefined
                }
                aria-invalid={errors.clientSecret ? true : undefined}
                aria-describedby={`${help("clientSecret")} ${err("clientSecret")}`}
                {...form.register("clientSecret", {
                  onChange: () => setStatus(""),
                })}
              />
              <FieldDescription id={help("clientSecret")}>
                {secretHelp(
                  "client secret",
                  "the OAuth client in Google Cloud",
                )}
              </FieldDescription>
              <FieldError id={err("clientSecret")}>
                {errors.clientSecret?.message}
              </FieldError>
            </Field>
          )}
          <Field data-invalid={errors.nativeIds ? true : undefined}>
            <FieldLabel htmlFor={`${id}-nativeIds`}>
              Native client IDs
            </FieldLabel>
            <Textarea
              id={`${id}-nativeIds`}
              autoComplete="off"
              spellCheck={false}
              className="min-h-20 font-mono text-small"
              aria-invalid={errors.nativeIds ? true : undefined}
              aria-describedby={`${help("nativeIds")} ${err("nativeIds")}`}
              {...form.register("nativeIds", {
                onChange: () => setStatus(""),
              })}
            />
            <FieldDescription id={help("nativeIds")}>
              One per line: the iOS and Android client IDs your app signs in
              with natively. Leave empty for web sign in only.
            </FieldDescription>
            <FieldError id={err("nativeIds")}>
              {errors.nativeIds?.message}
            </FieldError>
          </Field>
        </fieldset>
        <Field>
          <FieldLabel htmlFor={`${id}-callback`}>Callback URL</FieldLabel>
          <div className="flex items-center gap-1">
            <Input
              id={`${id}-callback`}
              readOnly
              value={provider.callback_url}
              className="font-mono text-small"
              aria-describedby={help("callback")}
            />
            <CopyButton
              value={provider.callback_url}
              label={`Copy ${text.name} callback URL`}
            />
          </div>
          <FieldDescription id={help("callback")}>
            {text.callbackHelp}
          </FieldDescription>
        </Field>
        <FormAlert message={message} />
        <ActionAlert problem={problem} />
        <div className="flex flex-wrap items-center gap-3">
          <Button
            type="submit"
            variant="secondary"
            disabled={!canEdit || isSubmitting || !isDirty}
          >
            {isSubmitting && (
              <Loader2 aria-hidden="true" className="animate-spin" />
            )}
            {`Save ${text.name}`}
          </Button>
          {provider.configured && (
            <Button
              type="button"
              variant="secondary"
              disabled={!canEdit}
              onClick={(event) => {
                focus.remember(event.currentTarget);
                setConfirmRemove(true);
              }}
            >
              {`Remove ${text.name}`}
            </Button>
          )}
          <span role="status" className="text-small text-ink-muted">
            {status}
          </span>
        </div>
      </form>
      <ConfirmDialog
        open={confirmRemove}
        onOpenChange={setConfirmRemove}
        title={`Remove ${text.name} sign in?`}
        description={`Users can no longer sign in with ${text.name}, and the saved ${isApple ? "private key" : "secret"} is deleted. Accounts already linked to users stay.`}
        action={`Remove ${text.name}`}
        destructive
        onConfirm={remove}
        onCloseAutoFocus={(event) => focus.restore(event)}
      />
    </SettingsSection>
  );
}
