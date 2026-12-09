"use client";

import { Loader2, ShieldAlert, X } from "lucide-react";
import { useId, useRef, useState } from "react";

import type { TableRules, TableRulesChange } from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FieldError } from "@/components/ui/field";
import { Input } from "@/components/ui/input";

import { alertMessage } from "./column-dialog";
import { operationPath, splitProblem } from "./field-errors";
import { describe, setRules } from "./operations";
import { useMigrationFlow } from "./review/use-migration-flow";
import {
  actionLabels,
  checkEntry,
  keywordLabels,
  keywordPrincipals,
  maxPrincipals,
  normalize,
  ruleActions,
  sameList,
  type KeywordPrincipal,
  type ListKind,
  type RuleAction,
} from "./rules";
import type { TabProps } from "./table-page";

type RuleErrors = Partial<Record<RuleAction, string>>;

/** Whether two sets of rules hold the same principals in every action. */
function sameRules(a: TableRules, b: TableRules): boolean {
  return ruleActions.every((action) => sameList(a[action], b[action]));
}

/** The actions whose list moved between `base` and `draft`. */
function changedActions(base: TableRules, draft: TableRules): RuleAction[] {
  return ruleActions.filter((action) => !sameList(base[action], draft[action]));
}

/** The rules a save must not send (AC-8): too many entries, or update or delete with nobody on read (`needs_read`). */
function checkRules(draft: TableRules): RuleErrors {
  const errors: RuleErrors = {};
  for (const action of ruleActions) {
    if (draft[action].length > maxPrincipals) {
      errors[action] = `A list holds at most ${maxPrincipals} entries.`;
    }
  }
  if (draft.read.length === 0) {
    for (const action of ["update", "delete"] as const) {
      if (draft[action].length > 0 && !errors[action]) {
        errors[action] =
          "Add someone to Read first. A rule that lets people change rows they cannot read never allows anything.";
      }
    }
  }
  return errors;
}

/**
 * The Permissions tab (spec 0034, AC-8): the four actions as fieldsets of checkboxes and lists, saved as one
 * `set_rules` holding only the actions changed here. A refetch replaces the form only while nothing is unsaved.
 */
export function PermissionsTab({ table, canChange }: TabProps) {
  const id = useId();
  const flow = useMigrationFlow();
  // `seen` is the saved rules this form last looked at, so a refetch is noticed while rendering.
  const [state, setState] = useState(() => ({
    base: table.rules,
    draft: table.rules,
    seen: table.rules,
  }));
  const [errors, setErrors] = useState<RuleErrors>({});
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [busy, setBusy] = useState(false);
  const save = useRef<HTMLButtonElement>(null);

  const saved = table.rules;
  if (state.seen !== saved) {
    // A refetch replaces the form only while nothing is unsaved; a save of these very lists makes them the base.
    setState((s) =>
      sameRules(s.draft, s.base)
        ? { base: saved, draft: saved, seen: saved }
        : sameRules(s.draft, saved)
          ? { base: saved, draft: s.draft, seen: saved }
          : { ...s, seen: saved },
    );
  }

  const { base, draft } = state;
  const changed = changedActions(base, draft);
  const dirty = changed.length > 0;
  const moved = dirty && !sameRules(base, saved);
  const empty = ruleActions.every((a) => saved[a].length === 0);
  const fieldsetId = (action: RuleAction) => `${id}-${action}`;

  const setList = (action: RuleAction, list: string[]) => {
    setState((s) => ({ ...s, draft: { ...s.draft, [action]: list } }));
    setErrors((e) => ({ ...e, [action]: undefined }));
  };

  const focusAction = (found: RuleErrors) => {
    const first = ruleActions.find((a) => found[a]);
    if (first) {
      document
        .getElementById(fieldsetId(first))
        ?.querySelector<HTMLElement>("button, input")
        ?.focus();
    }
  };

  const submit = async () => {
    setMessage(null);
    const found = checkRules(draft);
    setErrors(found);
    if (Object.keys(found).length > 0) {
      focusAction(found);
      return;
    }
    const rules: TableRulesChange = {};
    for (const action of changed) {
      rules[action] = normalize(draft[action]);
    }
    setBusy(true);
    const failure = await flow.plan(
      {
        description: describe.setRules(table.name),
        operations: [setRules(table.name, rules)],
      },
      { origin: save.current },
    );
    setBusy(false);
    if (failure === null) {
      return;
    }
    const split = splitProblem<RuleAction>(failure, (field) => {
      const path = operationPath(field);
      const action = /^\.(read|create|update|delete)\b/.exec(path?.rest ?? "");
      return path?.name === "rules" && action
        ? (action[1] as RuleAction)
        : undefined;
    });
    setErrors(split.fields);
    setMessage(alertMessage(split.alert));
    focusAction(split.fields);
  };

  return (
    <form
      noValidate
      className="flex flex-col gap-4"
      onSubmit={(event) => {
        event.preventDefault();
        void submit();
      }}
    >
      <section
        aria-labelledby={`${id}-who`}
        className="flex flex-col gap-2 rounded-md border border-border bg-surface p-4"
      >
        <h2 id={`${id}-who`} className="text-body-strong text-ink">
          Who each choice means
        </h2>
        <dl className="grid gap-x-4 gap-y-1 text-small sm:grid-cols-[max-content_1fr]">
          {keywordPrincipals.map((k) => (
            <div key={k} className="contents">
              <dt className="font-medium text-ink">{keywordLabels[k].label}</dt>
              <dd className="text-ink-muted">{keywordLabels[k].help}</dd>
            </div>
          ))}
          <dt className="font-medium text-ink">Labels</dt>
          <dd className="text-ink-muted">
            App users who carry the label (set on the Users page).
          </dd>
          <dt className="font-medium text-ink">Users</dt>
          <dd className="text-ink-muted">One app user, by their ID.</dd>
        </dl>
        <p className="text-small text-ink-muted">
          Server keys, project members and agent tokens with the admin scope
          skip these rules.
        </p>
      </section>

      {empty && (
        <div
          className="flex items-start gap-2 rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink"
          role="note"
        >
          <ShieldAlert aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
          No app user or visitor can reach this table yet.
        </div>
      )}

      {moved && (
        <p
          role="status"
          className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink"
        >
          The saved rules changed elsewhere while you were editing. Save sends
          only the actions you changed here; the others keep what is saved now.
        </p>
      )}

      <div className="grid gap-4 xl:grid-cols-2">
        {ruleActions.map((action) => (
          <ActionFieldset
            key={action}
            id={fieldsetId(action)}
            action={action}
            list={draft[action]}
            error={errors[action]}
            disabled={!canChange || busy}
            onChange={(list) => setList(action, list)}
          />
        ))}
      </div>

      <FormAlert message={message} />

      {canChange && (
        <div className="flex flex-wrap items-center gap-2">
          <Button ref={save} type="submit" disabled={busy || !dirty}>
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            Save
          </Button>
          <Button
            type="button"
            variant="secondary"
            disabled={busy || !dirty}
            onClick={() => {
              setState({ base: saved, draft: saved, seen: saved });
              setErrors({});
              setMessage(null);
            }}
          >
            Reset
          </Button>
          {dirty && (
            <span className="text-small text-ink-muted">
              {changed.length === 1
                ? "1 action changed"
                : `${changed.length} actions changed`}
            </span>
          )}
        </div>
      )}
    </form>
  );
}

/** One action (AC-8): a fieldset with its four checkboxes, its labels and its users. */
function ActionFieldset({
  id,
  action,
  list,
  error,
  disabled,
  onChange,
}: {
  id: string;
  action: RuleAction;
  list: string[];
  error?: string;
  disabled: boolean;
  onChange: (list: string[]) => void;
}) {
  const label = actionLabels[action];
  const toggle = (principal: KeywordPrincipal, on: boolean) =>
    onChange(on ? [...list, principal] : list.filter((p) => p !== principal));

  return (
    <fieldset
      id={id}
      aria-describedby={error ? `${id}-error` : undefined}
      className="flex min-w-0 flex-col gap-3 rounded-md border border-border bg-surface p-4 data-[invalid=true]:border-danger"
      data-invalid={error ? true : undefined}
    >
      <legend className="float-left mb-1 text-body-strong text-ink">
        {label}
      </legend>
      <div className="clear-both flex flex-col gap-2">
        {keywordPrincipals.map((principal) => {
          const boxId = `${id}-${principal}`;
          return (
            <div key={principal} className="flex items-center gap-2">
              <Checkbox
                id={boxId}
                checked={list.includes(principal)}
                disabled={disabled}
                onCheckedChange={(next) => toggle(principal, next === true)}
              />
              <label htmlFor={boxId} className="text-body text-ink">
                {keywordLabels[principal].label}
              </label>
            </div>
          );
        })}
      </div>
      <EntryList
        id={`${id}-labels`}
        kind="label"
        action={label}
        list={list}
        disabled={disabled}
        onChange={onChange}
      />
      <EntryList
        id={`${id}-users`}
        kind="user"
        action={label}
        list={list}
        disabled={disabled}
        onChange={onChange}
      />
      <FieldError id={`${id}-error`}>{error}</FieldError>
    </fieldset>
  );
}

/** The labels or the users of one action: an entry per principal with a remove button, and an add field. */
function EntryList({
  id,
  kind,
  action,
  list,
  disabled,
  onChange,
}: {
  id: string;
  kind: ListKind;
  action: string;
  list: string[];
  disabled: boolean;
  onChange: (list: string[]) => void;
}) {
  const prefix = `${kind}:`;
  const entries = list.filter((p) => p.startsWith(prefix));
  const [text, setText] = useState("");
  const [error, setError] = useState<string | null>(null);
  const noun = kind === "label" ? "label" : "user";
  const heading = kind === "label" ? "Labels" : "Users";

  const add = () => {
    const value = text.trim();
    const problem =
      checkEntry(kind, value) ??
      (list.includes(prefix + value) ? "Already in the list." : null) ??
      (list.length >= maxPrincipals
        ? `A list holds at most ${maxPrincipals} entries.`
        : null);
    setError(problem);
    if (problem) {
      document.getElementById(`${id}-input`)?.focus();
      return;
    }
    onChange([...list, prefix + value]);
    setText("");
  };

  return (
    <div className="flex flex-col gap-1.5">
      <p id={`${id}-heading`} className="text-small font-medium text-ink">
        {heading}
      </p>
      {entries.length > 0 ? (
        <ul
          aria-labelledby={`${id}-heading`}
          className="flex flex-wrap gap-1.5"
        >
          {entries.map((entry) => {
            const value = entry.slice(prefix.length);
            return (
              <li
                key={entry}
                className="inline-flex items-center gap-1 rounded-sm border border-border bg-surface-subtle py-0.5 pr-0.5 pl-2 font-mono text-mono-small text-ink"
              >
                {value}
                {!disabled && (
                  <Button
                    type="button"
                    variant="ghost"
                    size="icon-sm"
                    className="size-6"
                    aria-label={`Remove ${noun} ${value} from ${action}`}
                    onClick={() => {
                      onChange(list.filter((p) => p !== entry));
                      document.getElementById(`${id}-input`)?.focus();
                    }}
                  >
                    <X aria-hidden="true" />
                  </Button>
                )}
              </li>
            );
          })}
        </ul>
      ) : (
        <p className="text-small text-ink-muted">None</p>
      )}
      {!disabled && (
        <>
          <div className="flex items-center gap-2">
            <label htmlFor={`${id}-input`} className="sr-only">
              Add a {noun} to {action}
            </label>
            <Input
              id={`${id}-input`}
              value={text}
              placeholder={kind === "label" ? "admin" : "usr_…"}
              autoComplete="off"
              spellCheck={false}
              className="font-mono"
              aria-invalid={error ? true : undefined}
              aria-describedby={`${id}-input-error`}
              onChange={(event) => {
                setText(event.target.value);
                setError(null);
              }}
              onKeyDown={(event) => {
                if (event.key === "Enter") {
                  event.preventDefault();
                  add();
                }
              }}
            />
            <Button
              type="button"
              variant="secondary"
              aria-label={`Add ${noun} to ${action}`}
              onClick={add}
            >
              Add
            </Button>
          </div>
          <FieldError id={`${id}-input-error`}>{error}</FieldError>
        </>
      )}
    </div>
  );
}
