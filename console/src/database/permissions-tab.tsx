"use client";

import { Loader2, ShieldAlert } from "lucide-react";
import { useId, useRef, useState } from "react";

import type { TableRulesChange } from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import {
  changedActions,
  checkRules,
  focusFirstError,
  RuleFieldsets,
  sameRules,
  WhoEachChoiceMeans,
  type RuleErrors,
} from "@/components/rules/rules-editor";
import { Button } from "@/components/ui/button";

import { alertMessage } from "./column-dialog";
import { operationPath, splitProblem } from "./field-errors";
import { describe, setRules } from "./operations";
import { useMigrationFlow } from "./review/use-migration-flow";
import { normalize, ruleActions, type RuleAction } from "./rules";
import type { TabProps } from "./table-page";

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

  const focusAction = (found: RuleErrors) => focusFirstError(found, fieldsetId);

  const submit = async () => {
    setMessage(null);
    const found = checkRules(draft, "rows");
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
      <WhoEachChoiceMeans
        id={`${id}-who`}
        skipNote="Server keys, project members and agent tokens with the admin scope skip these rules."
      />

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

      <RuleFieldsets
        idOf={fieldsetId}
        draft={draft}
        errors={errors}
        disabled={!canChange || busy}
        onChange={setList}
      />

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
