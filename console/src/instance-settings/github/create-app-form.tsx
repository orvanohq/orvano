"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import { Controller, useForm, useWatch } from "react-hook-form";
import { OrvanoApiError } from "orvano";

import type { GitHubPublicUrlCheck } from "@orvano/management";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { TextField } from "@/auth/text-field";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";

import {
  createAppSchema,
  githubAppKey,
  postManifest,
  startBodyOf,
  startGitHubApp,
  type CreateAppValues,
} from "./github";
import { CiNotice } from "./notices";

// The server's field names, for its validation errors.
const fields = {
  owner: "owner",
  organization: "organization",
  name: "name",
} as const;

const owners = [
  { value: "user", label: "My personal GitHub account" },
  { value: "organization", label: "A GitHub organization" },
] as const;

/**
 * Create GitHub App (spec 0066, AC-16), for an admin: the owner and the App's name, then `github_app.start` and a form
 * `POST` of the manifest to GitHub, where the admin confirms. Off with the CI notice when GitHub cannot reach this
 * instance; a warning, but allowed, when it probably cannot.
 */
export function CreateAppForm({ check }: { check: GitHubPublicUrlCheck }) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [leaving, setLeaving] = useState(false);
  const form = useForm<CreateAppValues>({
    resolver: zodResolver(createAppSchema),
    defaultValues: { owner: "user", organization: "", name: "" },
  });
  const { errors, isSubmitting } = form.formState;
  const owner = useWatch({ control: form.control, name: "owner" });
  const unreachable = check.result === "unreachable";
  const busy = isSubmitting || leaving;

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const answer = await startGitHubApp(startBodyOf(values));
      if (answer.action_url === null || answer.manifest === null) {
        setMessage({
          title: "GitHub's address is missing",
          body: "Orvano answered without the manifest. Try again.",
        });
        return;
      }
      setLeaving(true);
      postManifest(answer.action_url, answer.manifest);
    } catch (error) {
      const next = applyProblem(form, error, fields, (problem) =>
        explain(problem),
      );
      if (
        error instanceof OrvanoApiError &&
        (error.code === "github.app_exists" ||
          error.code === "github.public_url_unreachable")
      ) {
        void client.invalidateQueries({ queryKey: githubAppKey });
      }
      setMessage(next);
    }
  });

  const help = (field: string) => `${id}-${field}-help`;
  const err = (field: string) => `${id}-${field}-error`;

  return (
    <form
      noValidate
      onSubmit={submit}
      aria-labelledby={`${id}-title`}
      className="flex max-w-xl flex-col gap-3 border-t border-border pt-4"
    >
      <h3 id={`${id}-title`} className="text-body font-semibold text-ink">
        Create the GitHub App
      </h3>
      <p className="text-small text-ink-muted">
        GitHub makes an App that belongs to this instance alone, with read only
        access to the repositories you install it on. You confirm it on
        GitHub&apos;s page, then come back here.
      </p>
      {unreachable && (
        <CiNotice title="GitHub cannot reach this instance, so it cannot send pushes here." />
      )}
      {check.result === "unlikely" && (
        <CiNotice title="GitHub probably cannot reach this instance. You can still create the App, but pushes may never arrive." />
      )}
      <Controller
        control={form.control}
        name="owner"
        render={({ field }) => (
          <fieldset className="flex flex-col gap-2" disabled={unreachable}>
            <legend className="mb-1 text-small font-medium text-ink">
              Who owns the App
            </legend>
            {owners.map((choice) => (
              <label
                key={choice.value}
                className="flex items-center gap-2 text-small text-ink"
              >
                <input
                  type="radio"
                  name={field.name}
                  value={choice.value}
                  checked={field.value === choice.value}
                  onChange={() => field.onChange(choice.value)}
                  onBlur={field.onBlur}
                  className="size-4 accent-primary"
                />
                {choice.label}
              </label>
            ))}
          </fieldset>
        )}
      />
      {owner === "organization" && (
        <TextField
          label="Organization"
          error={errors.organization}
          errorId={err("organization")}
          help={{
            id: help("organization"),
            text: "Its name on GitHub, as in github.com/acme-inc. You need to be an owner of it.",
          }}
        >
          <Input
            id={`${id}-organization`}
            disabled={unreachable}
            aria-invalid={errors.organization ? true : undefined}
            aria-describedby={`${help("organization")} ${err("organization")}`}
            aria-required="true"
            autoComplete="off"
            spellCheck={false}
            {...form.register("organization")}
          />
        </TextField>
      )}
      <TextField
        label="App name"
        error={errors.name}
        errorId={err("name")}
        help={{
          id: help("name"),
          text: "Optional, up to 34 characters. Leave it blank for Orvano and this instance's host name. If GitHub already has an App by that name, GitHub's page says so: come back and start again with another name.",
        }}
      >
        <Input
          id={`${id}-name`}
          disabled={unreachable}
          aria-invalid={errors.name ? true : undefined}
          aria-describedby={`${help("name")} ${err("name")}`}
          autoComplete="off"
          {...form.register("name")}
        />
      </TextField>
      <FormAlert message={message} />
      <div className="flex flex-wrap items-center gap-3">
        <Button
          type="submit"
          disabled={busy || unreachable}
          aria-describedby={unreachable ? `${id}-off` : undefined}
        >
          {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
          {busy ? "Opening GitHub…" : "Create GitHub App"}
        </Button>
        {unreachable && (
          <span id={`${id}-off`} className="text-small text-ink-muted">
            Give the instance a public URL first.
          </span>
        )}
      </div>
    </form>
  );
}

function explain(problem: OrvanoApiError): FormMessage | null {
  if (problem.code === "github.app_exists") {
    return {
      title: "A GitHub App is already set up",
      body: "Someone created it a moment ago. The page now shows it.",
    };
  }
  return null;
}
