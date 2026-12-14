import { TriangleAlert } from "lucide-react";
import type { UseFormRegisterReturn } from "react-hook-form";

import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FieldError } from "@/components/ui/field";
import { Label } from "@/components/ui/label";

import {
  adminScope,
  agentScopes,
  lifetimeChoices,
  type AgentScope,
} from "./agent-tokens";
import { scopeGroups } from "@/project-settings/api-keys";

/**
 * The agent token scopes (spec 0033, AC-22; shared with the OAuth consent page, spec 0063): the sixteen service scopes
 * grouped by service with "Select all" and "Clear", then `admin` apart with its warning. "Select all" never adds
 * `admin`. `adminRequested` adds a note that the app asked for it.
 */
export function AgentScopeFieldset({
  id,
  value,
  onChange,
  error,
  adminRequested = false,
}: {
  id: string;
  value: AgentScope[];
  onChange: (scopes: AgentScope[]) => void;
  error?: string;
  adminRequested?: boolean;
}) {
  const chosen = new Set<AgentScope>(value);
  const toggle = (scope: AgentScope, on: boolean) => {
    const next = new Set(chosen);
    if (on) {
      next.add(scope);
    } else {
      next.delete(scope);
    }
    onChange(agentScopes.filter((s) => next.has(s)));
  };
  return (
    <fieldset
      className="flex flex-col gap-2"
      aria-describedby={`${id}-scopes-help ${id}-scopes-error`}
      aria-invalid={error ? true : undefined}
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <legend className="text-small font-medium text-ink">Scopes</legend>
        <span className="flex gap-1">
          <Button
            type="button"
            variant="ghost"
            size="sm"
            onClick={() =>
              onChange(
                agentScopes.filter(
                  (s) => s !== adminScope || chosen.has(adminScope),
                ),
              )
            }
          >
            Select all
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="sm"
            onClick={() => onChange([])}
          >
            Clear
          </Button>
        </span>
      </div>
      <p id={`${id}-scopes-help`} className="text-small text-ink-muted">
        Write does not include read. The agent never gets more than your own
        role allows.
      </p>
      <div className="grid grid-cols-[1fr_auto_auto] items-center gap-x-4 gap-y-2 rounded-md border border-border p-3">
        {scopeGroups.map((group) => (
          <div key={group.service} className="contents">
            <span className="text-small text-ink">{group.service}</span>
            {(["read", "write"] as const).map((kind) => {
              // Every service scope is an agent scope too.
              const scope = group[kind] as AgentScope | undefined;
              if (!scope) {
                return <span key={kind} aria-hidden="true" />;
              }
              const box = `${id}-${scope}`;
              return (
                <span key={scope} className="flex items-center gap-2">
                  <Checkbox
                    id={box}
                    checked={chosen.has(scope)}
                    onCheckedChange={(on) => toggle(scope, on === true)}
                    aria-label={`${group.service} ${kind} (${scope})`}
                  />
                  <Label
                    htmlFor={box}
                    className="text-small font-normal text-ink-muted"
                  >
                    {kind === "read" ? "Read" : "Write"}
                  </Label>
                </span>
              );
            })}
          </div>
        ))}
      </div>
      <div className="flex items-start gap-2 rounded-md border border-border p-3">
        <Checkbox
          id={`${id}-${adminScope}`}
          checked={chosen.has(adminScope)}
          onCheckedChange={(on) => toggle(adminScope, on === true)}
          aria-describedby={`${id}-admin-help`}
          className="mt-0.5"
        />
        <div className="flex flex-col gap-0.5">
          <Label
            htmlFor={`${id}-${adminScope}`}
            className="text-small font-medium text-ink"
          >
            Admin ({adminScope})
          </Label>
          <p
            id={`${id}-admin-help`}
            className="flex items-start gap-1 text-small text-ink-muted"
          >
            <TriangleAlert
              aria-hidden="true"
              className="mt-0.5 size-4 shrink-0 text-warning"
            />
            <span>
              Skips every table permission rule.
              {adminRequested && " The app asked for admin access."}
            </span>
          </p>
        </div>
      </div>
      <FieldError id={`${id}-scopes-error`}>{error}</FieldError>
    </fieldset>
  );
}

/** The lifetime choices, 8 hours chosen first (spec 0033, AC-22), as radio buttons bound to a form field. */
export function LifetimeFieldset({
  register,
}: {
  register: UseFormRegisterReturn;
}) {
  return (
    <fieldset className="flex flex-col gap-2">
      <legend className="text-small font-medium text-ink">Expires after</legend>
      <div className="flex flex-col gap-2">
        {lifetimeChoices.map((choice) => (
          <label
            key={choice.seconds}
            className="flex items-center gap-2 text-small text-ink"
          >
            <input
              type="radio"
              value={String(choice.seconds)}
              className="size-4 accent-primary"
              {...register}
            />
            {choice.label}
          </label>
        ))}
      </div>
    </fieldset>
  );
}

/** "Dry run only": the agent may preview changes but never make them. */
export function DryRunField({
  id,
  checked,
  onChange,
}: {
  id: string;
  checked: boolean;
  onChange: (on: boolean) => void;
}) {
  return (
    <div className="flex items-start gap-2">
      <Checkbox
        id={`${id}-dry`}
        role="switch"
        checked={checked}
        onCheckedChange={(on) => onChange(on === true)}
        aria-describedby={`${id}-dry-help`}
        className="mt-0.5"
      />
      <div className="flex flex-col gap-0.5">
        <Label
          htmlFor={`${id}-dry`}
          className="text-small font-medium text-ink"
        >
          Dry run only
        </Label>
        <p id={`${id}-dry-help`} className="text-small text-ink-muted">
          The agent can preview changes but never make them.
        </p>
      </div>
    </div>
  );
}
