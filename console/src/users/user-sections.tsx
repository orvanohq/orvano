"use client";

import { Loader2, X } from "lucide-react";
import { useId, useRef, useState, type KeyboardEvent } from "react";
import { OrvanoApiError } from "orvano";

import type { User } from "@orvano/management";

import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { FieldDescription, FieldError } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { SettingsSection } from "@/project-settings/settings-section";

import { useReturnFocus } from "./return-focus";
import {
  fieldProblem,
  labelPattern,
  labelRule,
  maxLabels,
  passwordUnproven,
  useSaveUser,
} from "./users";

type SectionProps = { project: string; user: User; canEdit: boolean };

function sameLabels(a: readonly string[], b: readonly string[]): boolean {
  return a.length === b.length && a.every((label, i) => label === b[i]);
}

/**
 * Labels (spec 0027, AC-4 and AC-18): chips to remove, a field to add one, and Save, which replaces the whole set.
 * The format is checked here first; the server's own refusals land under the field.
 */
export function LabelsSection({ project, user, canEdit }: SectionProps) {
  const id = useId();
  const save = useSaveUser(project, user.id);
  const input = useRef<HTMLInputElement>(null);
  const [draft, setDraft] = useState<string[]>(() => [...user.labels]);
  const [text, setText] = useState("");
  const [error, setError] = useState<string | undefined>();
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [status, setStatus] = useState("");
  const [saving, setSaving] = useState(false);
  const changed = !sameLabels(draft, user.labels);

  const add = () => {
    const value = text.trim();
    setStatus("");
    if (!value) {
      setError("Type a label to add.");
      return;
    }
    if (!labelPattern.test(value)) {
      setError(labelRule);
      return;
    }
    if (draft.includes(value)) {
      setError(`The user already has the label ${value}.`);
      return;
    }
    if (draft.length >= maxLabels) {
      setError(`A user has at most ${maxLabels} labels.`);
      return;
    }
    setDraft([...draft, value].sort());
    setText("");
    setError(undefined);
  };

  const remove = (label: string) => {
    setDraft(draft.filter((l) => l !== label));
    setStatus("");
    setError(undefined);
    // The chip's button is gone; keep the keyboard in the section.
    input.current?.focus();
  };

  const submit = async () => {
    setProblem(null);
    setError(undefined);
    setStatus("");
    setSaving(true);
    try {
      const next = await save({ labels: draft });
      setDraft([...next.labels]);
      setStatus("Labels saved.");
    } catch (failure) {
      const message = fieldProblem(failure, "labels");
      if (message) {
        setError(message);
        input.current?.focus();
      } else {
        setProblem(problemOf(failure));
      }
    } finally {
      setSaving(false);
    }
  };

  const onKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.key === "Enter") {
      event.preventDefault();
      add();
    }
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Labels"
      description="Short tags such as admin or pro. Your app reads them from the user's access token; Orvano reads them fresh on every request."
    >
      <div className="flex max-w-xl flex-col gap-4">
        {draft.length === 0 ? (
          <p className="text-body text-ink-muted">No labels.</p>
        ) : (
          <ul className="flex flex-wrap gap-2" aria-label="Labels to save">
            {draft.map((label) => (
              <li key={label}>
                <Badge variant="brand" className="h-7 gap-1 pr-1 font-mono">
                  {label}
                  {canEdit && (
                    <button
                      type="button"
                      onClick={() => remove(label)}
                      aria-label={`Remove label ${label}`}
                      className="inline-flex size-5 items-center justify-center rounded-sm outline-none hover:bg-surface focus-visible:ring-2 focus-visible:ring-ring"
                    >
                      <X aria-hidden="true" className="size-3.5" />
                    </button>
                  )}
                </Badge>
              </li>
            ))}
          </ul>
        )}
        <div className="flex flex-col gap-1">
          <Label htmlFor={`${id}-add`}>Add a label</Label>
          <div className="flex gap-2">
            <Input
              id={`${id}-add`}
              ref={input}
              value={text}
              disabled={!canEdit}
              autoComplete="off"
              spellCheck={false}
              aria-invalid={error ? true : undefined}
              aria-describedby={`${id}-add-help ${id}-add-error`}
              onChange={(event) => {
                setText(event.target.value);
                setError(undefined);
              }}
              onKeyDown={onKeyDown}
              className="font-mono"
            />
            <Button
              type="button"
              variant="secondary"
              disabled={!canEdit}
              onClick={add}
            >
              Add
            </Button>
          </div>
          <FieldDescription id={`${id}-add-help`}>
            Lowercase letters, digits, _ and -, up to 36 characters, and at most{" "}
            {maxLabels} labels. Keep personal data out of labels.
          </FieldDescription>
          <FieldError id={`${id}-add-error`}>{error}</FieldError>
        </div>
        <ActionAlert problem={problem} />
        <div className="flex items-center gap-3">
          <Button
            type="button"
            disabled={!canEdit || !changed || saving}
            onClick={() => void submit()}
          >
            {saving && <Loader2 aria-hidden="true" className="animate-spin" />}
            Save labels
          </Button>
          <span role="status" className="text-small text-ink-muted">
            {status}
          </span>
        </div>
      </div>
    </SettingsSection>
  );
}

/**
 * Email (spec 0027, AC-5 and AC-18): change or remove the email, and mark it verified or not. Marking it verified
 * asks first, since a password set before it stays.
 */
export function EmailSection({ project, user, canEdit }: SectionProps) {
  const id = useId();
  const save = useSaveUser(project, user.id);
  const focus = useReturnFocus();
  const field = useRef<HTMLInputElement>(null);
  const [email, setEmail] = useState(user.email ?? "");
  const [error, setError] = useState<string | undefined>();
  const [verifiedError, setVerifiedError] = useState<string | undefined>();
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [status, setStatus] = useState("");
  const [saving, setSaving] = useState(false);
  const [confirmVerified, setConfirmVerified] = useState(false);
  const value = email.trim();
  const changed = value !== (user.email ?? "");

  const fail = (failure: unknown) => {
    const onEmail =
      failure instanceof OrvanoApiError && failure.code === "user.email_taken"
        ? "Another user of this project has this email."
        : fieldProblem(failure, "email");
    const onVerified = fieldProblem(failure, "email_verified");
    if (onEmail || onVerified) {
      setError(onEmail);
      setVerifiedError(onVerified);
      if (onEmail) {
        field.current?.focus();
      }
    } else {
      setProblem(problemOf(failure));
    }
  };

  const change = async () => {
    setProblem(null);
    setError(undefined);
    setVerifiedError(undefined);
    setStatus("");
    setSaving(true);
    try {
      const next = await save({ email: value === "" ? null : value });
      setEmail(next.email ?? "");
      setStatus(next.email ? "Email changed." : "Email removed.");
    } catch (failure) {
      fail(failure);
    } finally {
      setSaving(false);
    }
  };

  const markVerified = async (verified: boolean) => {
    setProblem(null);
    setVerifiedError(undefined);
    setStatus("");
    try {
      await save({ email_verified: verified });
      setStatus(
        verified
          ? "The email is marked verified."
          : "The email is marked not verified.",
      );
    } catch (failure) {
      fail(failure);
    }
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Email"
      description="A changed email is not verified until the user proves it or you mark it verified. The user's Google or Apple accounts keep their own email."
    >
      <form
        noValidate
        onSubmit={(event) => {
          event.preventDefault();
          void change();
        }}
        className="flex max-w-xl flex-col gap-4"
      >
        <div className="flex flex-col gap-1">
          <Label htmlFor={`${id}-email`}>Email</Label>
          <Input
            id={`${id}-email`}
            ref={field}
            type="email"
            value={email}
            disabled={!canEdit}
            autoComplete="off"
            spellCheck={false}
            aria-invalid={error ? true : undefined}
            aria-describedby={`${id}-email-help ${id}-email-error`}
            onChange={(event) => {
              setEmail(event.target.value);
              setError(undefined);
            }}
          />
          <FieldDescription id={`${id}-email-help`}>
            Leave it blank to remove the email. A user with a password needs
            one.
          </FieldDescription>
          <FieldError id={`${id}-email-error`}>{error}</FieldError>
        </div>
        <div>
          <Button
            type="submit"
            variant="secondary"
            disabled={!canEdit || !changed || saving}
          >
            {saving && <Loader2 aria-hidden="true" className="animate-spin" />}
            Change email
          </Button>
        </div>
      </form>
      <div className="flex max-w-xl flex-col gap-2 border-t border-border pt-4">
        <p className="text-body text-ink">
          {!user.email
            ? "There is no email to verify."
            : user.email_verified
              ? "The email is verified."
              : "The email is not verified."}
        </p>
        <div>
          {user.email_verified ? (
            <Button
              type="button"
              variant="secondary"
              disabled={!canEdit || !user.email}
              onClick={() => void markVerified(false)}
            >
              Mark as not verified
            </Button>
          ) : (
            <Button
              type="button"
              variant="secondary"
              disabled={!canEdit || !user.email}
              onClick={(event) => {
                focus.remember(event.currentTarget);
                setConfirmVerified(true);
              }}
            >
              Mark as verified
            </Button>
          )}
        </div>
        <FieldError>{verifiedError}</FieldError>
      </div>
      <ActionAlert problem={problem} />
      <span role="status" className="text-small text-ink-muted empty:hidden">
        {status}
      </span>
      <ConfirmDialog
        open={confirmVerified}
        onOpenChange={setConfirmVerified}
        title="Mark the email as verified?"
        description={
          user.has_password
            ? "Do this only when you know the user owns this email. The password stays as it is, even one set before anyone proved the email."
            : "Do this only when you know the user owns this email."
        }
        action="Mark as verified"
        onConfirm={() => markVerified(true)}
        onCloseAutoFocus={(event) => focus.restore(event)}
      />
    </SettingsSection>
  );
}

/**
 * Password (spec 0027, AC-6 and AC-18): whether one is set, the note when it was set before the email was verified
 * or the email is unverified, and setting or clearing it. Both end every session of the user, so both ask first.
 */
export function PasswordSection({ project, user, canEdit }: SectionProps) {
  const id = useId();
  const save = useSaveUser(project, user.id);
  const field = useRef<HTMLInputElement>(null);
  const setButton = useRef<HTMLButtonElement>(null);
  const focus = useReturnFocus(() =>
    field.current?.disabled ? null : field.current,
  );
  const [password, setPassword] = useState("");
  const [error, setError] = useState<string | undefined>();
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [status, setStatus] = useState("");
  const [confirm, setConfirm] = useState<"set" | "clear">("set");
  const [confirmOpen, setConfirmOpen] = useState(false);
  const unproven = passwordUnproven(user);

  const run = async (body: { password: string | null }) => {
    setProblem(null);
    setError(undefined);
    setStatus("");
    try {
      await save(body);
      setPassword("");
      setStatus(
        body.password === null
          ? "Password cleared. Every session of the user ended."
          : "Password set. Every session of the user ended.",
      );
    } catch (failure) {
      const message = fieldProblem(failure, "password");
      if (message) {
        setError(message);
      } else {
        setProblem(problemOf(failure));
      }
    }
  };

  const clearButton = (
    <Button
      type="button"
      variant="secondary"
      disabled={!canEdit}
      onClick={(event) => {
        focus.remember(event.currentTarget);
        setConfirm("clear");
        setConfirmOpen(true);
      }}
    >
      Clear password
    </Button>
  );

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Password"
      description="Setting or clearing the password ends every session of the user. The project's password rules apply."
    >
      <div className="flex max-w-xl flex-col gap-4">
        <p className="text-body text-ink">
          {user.has_password ? "A password is set." : "No password is set."}
        </p>
        {unproven && (
          <div className="flex flex-col items-start gap-3 rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
            <p>
              {user.email_verified_at === null
                ? "The email is not verified, so this password may have been set by someone who does not own the email."
                : "This password was set before the email was verified, so it may have been set by someone who did not own the email then."}{" "}
              Clearing it leaves magic link and passcode sign in.
            </p>
            {clearButton}
          </div>
        )}
        <form
          noValidate
          onSubmit={(event) => {
            event.preventDefault();
            setStatus("");
            if (password === "") {
              setError("Enter a password.");
              field.current?.focus();
              return;
            }
            focus.remember(setButton.current);
            setConfirm("set");
            setConfirmOpen(true);
          }}
          className="flex flex-col gap-3"
        >
          <div className="flex flex-col gap-1">
            <Label htmlFor={`${id}-password`}>New password</Label>
            <Input
              id={`${id}-password`}
              ref={field}
              type="password"
              value={password}
              disabled={!canEdit || !user.email}
              autoComplete="new-password"
              aria-invalid={error ? true : undefined}
              aria-describedby={`${id}-password-help ${id}-password-error`}
              onChange={(event) => {
                setPassword(event.target.value);
                setError(undefined);
              }}
            />
            <FieldDescription id={`${id}-password-help`}>
              {user.email
                ? "Tell the user through a channel you trust; Orvano sends no email for this."
                : "Add an email first: a password needs one."}
            </FieldDescription>
            <FieldError id={`${id}-password-error`}>{error}</FieldError>
          </div>
          <div className="flex flex-wrap gap-2">
            <Button
              ref={setButton}
              type="submit"
              variant="secondary"
              disabled={!canEdit || !user.email}
            >
              Set password
            </Button>
            {user.has_password && !unproven && clearButton}
          </div>
        </form>
        <ActionAlert problem={problem} />
        <span role="status" className="text-small text-ink-muted empty:hidden">
          {status}
        </span>
      </div>
      <ConfirmDialog
        open={confirmOpen}
        onOpenChange={setConfirmOpen}
        title={
          confirm === "clear" ? "Clear the password?" : "Set a new password?"
        }
        description={
          confirm === "clear"
            ? "The user can no longer sign in with a password, and every session they have ends now. Magic link and passcode keep working."
            : "This replaces the user's password and ends every session they have now, so they sign in again."
        }
        action={confirm === "clear" ? "Clear password" : "Set password"}
        destructive={confirm === "clear"}
        onConfirm={() =>
          run({ password: confirm === "clear" ? null : password })
        }
        onCloseAutoFocus={(event) => focus.restore(event)}
      />
    </SettingsSection>
  );
}
