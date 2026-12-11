"use client";

import { useQueryClient } from "@tanstack/react-query";
import { Loader2, ShieldAlert } from "lucide-react";
import { useId, useRef, useState } from "react";

import type { Bucket, BucketRulesChange } from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import {
  changedActions,
  checkRules,
  defaultKeywordText,
  focusFirstError,
  RuleFieldsets,
  sameRules,
  WhoEachChoiceMeans,
  type KeywordText,
  type RuleErrors,
} from "@/components/rules/rules-editor";
import { Button } from "@/components/ui/button";
import { alertMessage } from "@/database/column-dialog";
import { splitProblem } from "@/database/field-errors";
import {
  actionLabels,
  normalize,
  ruleActions,
  type RuleAction,
} from "@/database/rules";
import { ConfirmDialog } from "@/members/confirm-dialog";

import { BucketPage, type BucketTabProps } from "./bucket-page";
import { bucketKey, bucketsKey, updateBucket } from "./buckets";

/** In a bucket the owner is the file's (spec 0052, AC-20). */
const fileKeywordText: KeywordText = {
  ...defaultKeywordText,
  owner: {
    label: "The file's owner",
    help: "The user whose ID is the file's owner_id. On upload, the user the new file is for.",
  },
};

/** The Rules tab (spec 0052, AC-20). */
export function RulesTab() {
  return (
    <BucketPage readOnlyNote="You have read access. Developers and admins change a bucket's rules.">
      {(props) => <RulesForm key={props.bucket.id} {...props} />}
    </BucketPage>
  );
}

/** The actions a change opens to `any` or `guests` that were not open to them before. */
function opened(base: Bucket["rules"], changed: BucketRulesChange) {
  return ruleActions.filter((action) => {
    const list = changed[action];
    return (
      list !== undefined &&
      list !== null &&
      (["any", "guests"] as const).some(
        (k) => list.includes(k) && !base[action].includes(k),
      )
    );
  });
}

function verbList(actions: readonly RuleAction[]) {
  const words = actions.map((a) => actionLabels[a].toLowerCase());
  return words.length <= 1
    ? (words[0] ?? "")
    : `${words.slice(0, -1).join(", ")} and ${words[words.length - 1]}`;
}

function RulesForm({ project, bucket, canChange }: BucketTabProps) {
  const id = useId();
  const client = useQueryClient();
  const saved = bucket.rules;
  const [state, setState] = useState(() => ({
    base: saved,
    draft: saved,
    seen: saved,
  }));
  const [errors, setErrors] = useState<RuleErrors>({});
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [status, setStatus] = useState("");
  const [busy, setBusy] = useState(false);
  const [asking, setAsking] = useState<RuleAction[] | null>(null);
  const save = useRef<HTMLButtonElement>(null);

  if (state.seen !== saved) {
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

  const change = (): BucketRulesChange => {
    const rules: BucketRulesChange = {};
    for (const action of changed) {
      rules[action] = normalize(draft[action]);
    }
    return rules;
  };

  const send = async () => {
    setBusy(true);
    setMessage(null);
    try {
      const next = await updateBucket(project, bucket.name, {
        rules: change(),
      });
      client.setQueryData(bucketKey(project, bucket.name), next);
      void client.invalidateQueries({ queryKey: bucketsKey(project) });
      setState({ base: next.rules, draft: next.rules, seen: next.rules });
      setStatus("Rules saved.");
    } catch (error) {
      const split = splitProblem<RuleAction>(error, (field) => {
        const match = /^rules\.(read|create|update|delete)\b/.exec(field);
        return match ? (match[1] as RuleAction) : undefined;
      });
      setErrors(split.fields);
      setMessage(alertMessage(split.alert));
      focusFirstError(split.fields, fieldsetId);
    } finally {
      setBusy(false);
    }
  };

  const submit = () => {
    setStatus("");
    setMessage(null);
    const found = checkRules(draft, "files");
    setErrors(found);
    if (Object.keys(found).length > 0) {
      focusFirstError(found, fieldsetId);
      return;
    }
    const wider = opened(base, change());
    if (wider.length > 0) {
      setAsking(wider);
      return;
    }
    void send();
  };

  return (
    <form
      noValidate
      className="flex flex-col gap-4"
      onSubmit={(event) => {
        event.preventDefault();
        submit();
      }}
    >
      <WhoEachChoiceMeans
        id={`${id}-who`}
        keywordText={fileKeywordText}
        skipNote="Server keys, project members and agent tokens with the admin scope skip these rules. A signed link works for whoever holds it."
      />

      {empty && (
        <div
          role="note"
          className="flex items-start gap-2 rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink"
        >
          <ShieldAlert aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
          No app user or visitor can reach this bucket&apos;s files yet.
        </div>
      )}

      {moved && (
        <p
          role="status"
          className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink"
        >
          The saved rules changed elsewhere while you were editing. Save sends
          only the lists you changed here; the others keep what is saved now.
        </p>
      )}

      <RuleFieldsets
        idOf={fieldsetId}
        draft={draft}
        errors={errors}
        disabled={!canChange || busy}
        keywordText={fileKeywordText}
        onChange={(action, list) => {
          setState((s) => ({ ...s, draft: { ...s.draft, [action]: list } }));
          setErrors((e) => ({ ...e, [action]: undefined }));
          setStatus("");
        }}
      />

      <FormAlert message={message} />
      <p role="status" className="text-small text-ink empty:hidden">
        {status}
      </p>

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
                ? "1 list changed"
                : `${changed.length} lists changed`}
            </span>
          )}
        </div>
      )}

      <ConfirmDialog
        open={asking !== null}
        onOpenChange={(next) => !next && setAsking(null)}
        title={`Let anyone, signed in or not, ${verbList(asking ?? [])} files in ${bucket.name}?`}
        description="Every caller of your app, signed in or not, gets this through the client API. You can narrow it again later."
        action="Save rules"
        onConfirm={send}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          save.current?.focus();
        }}
      />
    </form>
  );
}
