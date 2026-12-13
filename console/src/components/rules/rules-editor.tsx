"use client";

import { X } from "lucide-react";
import { useState } from "react";

import type { TableRules } from "@orvano/management";

import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FieldError } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  actionLabels,
  checkEntry,
  keywordLabels,
  keywordPrincipals,
  maxPrincipals,
  ruleActions,
  sameList,
  type KeywordPrincipal,
  type ListKind,
  type RuleAction,
} from "@/database/rules";

/**
 * The principal editor the Database Permissions tab (spec 0034) and the Storage Rules tab (spec 0052, AC-20) share:
 * the four actions as fieldsets of keyword checkboxes, labels and users, the panel that says who each choice means,
 * and the checks a save runs first.
 */

export type RuleErrors = Partial<Record<RuleAction, string>>;

/** The checkbox label and help of each keyword; a tab may rename one (Storage's owner is the file's). */
export type KeywordText = Record<
  KeywordPrincipal,
  { label: string; help: string }
>;

export const defaultKeywordText: KeywordText = keywordLabels;

/** Whether two sets of rules hold the same principals in every action. */
export function sameRules(a: TableRules, b: TableRules): boolean {
  return ruleActions.every((action) => sameList(a[action], b[action]));
}

/** The actions whose list moved between `base` and `draft`. */
export function changedActions(
  base: TableRules,
  draft: TableRules,
): RuleAction[] {
  return ruleActions.filter((action) => !sameList(base[action], draft[action]));
}

/**
 * The rules a save must not send: too many entries, or update or delete with nobody on read (`needs_read`). `noun`
 * names what the rules guard ("rows", "files").
 */
export function checkRules(draft: TableRules, noun: string): RuleErrors {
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
          `Add someone to Read first. A rule that lets people change ${noun} they cannot read never allows anything.`;
      }
    }
  }
  return errors;
}

/** Focuses the first control of the first action with an error. */
export function focusFirstError(
  found: RuleErrors,
  idOf: (action: RuleAction) => string,
) {
  const first = ruleActions.find((a) => found[a]);
  if (first) {
    document
      .getElementById(idOf(first))
      ?.querySelector<HTMLElement>("button, input")
      ?.focus();
  }
}

/** Who each keyword, a label and a user mean, above the lists. */
export function WhoEachChoiceMeans({
  id,
  keywordText = defaultKeywordText,
  skipNote,
}: {
  id: string;
  keywordText?: KeywordText;
  skipNote: string;
}) {
  return (
    <section
      aria-labelledby={id}
      className="flex flex-col gap-2 rounded-md border border-border bg-surface p-4"
    >
      <h2 id={id} className="text-body-strong text-ink">
        Who each choice means
      </h2>
      <dl className="grid gap-x-4 gap-y-1 text-small sm:grid-cols-[max-content_1fr]">
        {keywordPrincipals.map((k) => (
          <div key={k} className="contents">
            <dt className="font-medium text-ink">{keywordText[k].label}</dt>
            <dd className="text-ink-muted">{keywordText[k].help}</dd>
          </div>
        ))}
        <dt className="font-medium text-ink">Labels</dt>
        <dd className="text-ink-muted">
          App users who carry the label (set on the Users page).
        </dd>
        <dt className="font-medium text-ink">Users</dt>
        <dd className="text-ink-muted">One app user, by their ID.</dd>
      </dl>
      <p className="text-small text-ink-muted">{skipNote}</p>
    </section>
  );
}

/** The four actions side by side. */
export function RuleFieldsets({
  idOf,
  draft,
  errors,
  disabled,
  keywordText = defaultKeywordText,
  onChange,
}: {
  idOf: (action: RuleAction) => string;
  draft: TableRules;
  errors: RuleErrors;
  disabled: boolean;
  keywordText?: KeywordText;
  onChange: (action: RuleAction, list: string[]) => void;
}) {
  return (
    <div className="grid gap-4 xl:grid-cols-2">
      {ruleActions.map((action) => (
        <ActionFieldset
          key={action}
          id={idOf(action)}
          action={action}
          list={draft[action]}
          error={errors[action]}
          disabled={disabled}
          keywordText={keywordText}
          onChange={(list) => onChange(action, list)}
        />
      ))}
    </div>
  );
}

/** One action: a fieldset with its four checkboxes, its labels and its users. */
function ActionFieldset({
  action,
  ...rest
}: {
  id: string;
  action: RuleAction;
  list: string[];
  error?: string;
  disabled: boolean;
  keywordText: KeywordText;
  onChange: (list: string[]) => void;
}) {
  return <PrincipalFieldset label={actionLabels[action]} {...rest} />;
}

/**
 * One list of principals as a fieldset: a checkbox per keyword, then its labels and its users. The rule tabs show one
 * per action; a function's invoke rule (spec 0068, AC-11) shows one with no `owner`.
 */
export function PrincipalFieldset({
  id,
  label,
  list,
  error,
  disabled,
  keywords = keywordPrincipals,
  keywordText = defaultKeywordText,
  onChange,
}: {
  id: string;
  label: string;
  list: string[];
  error?: string;
  disabled: boolean;
  keywords?: readonly KeywordPrincipal[];
  keywordText?: KeywordText;
  onChange: (list: string[]) => void;
}) {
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
        {keywords.map((principal) => {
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
                {keywordText[principal].label}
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
