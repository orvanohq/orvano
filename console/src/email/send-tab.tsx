"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Info, X } from "lucide-react";
import Link from "next/link";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import { Controller, useForm, useWatch } from "react-hook-form";
import { z } from "zod";

import type {
  EmailSend,
  EmailTopic,
  SendEmailRequest,
} from "@orvano/management";
import { OrvanoApiError } from "orvano";

import { previewDocument, render, type Rendered } from "@/auth-email/render";
import { useAuthTemplatesQuery } from "@/auth-email/templates";
import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { hasRole, useRole } from "@/auth/roles";
import { useSession } from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import {
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { SettingsSection } from "@/project-settings/settings-section";
import { useProject } from "@/projects/projects";
import { emailNav } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

import { RecipientCounts, SendStatus } from "./recent-sends";
import {
  createSend,
  maxRecipients,
  sampleUnsubscribeUrl,
  sendsKey,
  topicVariables,
  unknownVariable,
  useSendQuery,
  useUserSearchQuery,
  userVariables,
  usersText,
  variableHelp,
  type ChosenUser,
} from "./sends";
import { subscribersText, useAllTopicsQuery } from "./topics";

/**
 * Email, Send (spec 0054, AC-27): one email to chosen users or to a topic's subscribers. A developer or admin writes
 * it, sees the variables and a sandboxed preview, confirms the recipient estimate and then follows the send's status;
 * a viewer gets a note and reads the Recent sends below.
 */
export function SendTab({ project }: { project: string }) {
  const id = useId();
  const canSend = hasRole(useRole(), "developer");
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Send an email"
      description="One message to users you pick, or to everyone subscribed to a topic. Each recipient gets their own copy."
    >
      {canSend ? (
        <Composer project={project} />
      ) : (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          Viewers can read the sends below. Developers and admins can send
          email.
        </p>
      )}
    </SettingsSection>
  );
}

const emailish = (v: string) => /^[^\s@]+@[^\s@]+$/.test(v);

const schema = z
  .object({
    mode: z.enum(["users", "topic"]),
    topic: z.string(),
    subject: z
      .string()
      .min(1, "Enter a subject.")
      .max(200, "A subject has at most 200 characters.")
      .refine((v) => !/[\r\n]/.test(v), "Keep the subject on one line."),
    text: z
      .string()
      .min(1, "Enter the text.")
      .max(50_000, "The text has at most 50,000 characters."),
    html: z.string().max(100_000, "The HTML has at most 100,000 characters."),
    replyTo: z
      .string()
      .trim()
      .max(254, "An email address has at most 254 characters.")
      .refine(
        (v) => v === "" || emailish(v),
        "Enter an email address, like support@example.com.",
      ),
  })
  .superRefine((values, ctx) => {
    if (values.mode === "topic" && values.topic === "") {
      ctx.addIssue({
        code: "custom",
        path: ["topic"],
        message: "Choose a topic.",
      });
    }
    const allowed = values.mode === "topic" ? topicVariables : userVariables;
    for (const field of ["subject", "text", "html"] as const) {
      const name = unknownVariable(values[field], allowed);
      if (name) {
        ctx.addIssue({
          code: "custom",
          path: [field],
          message: (topicVariables as readonly string[]).includes(name)
            ? `{{${name}}} works only in a topic send.`
            : `{{${name}}} is not a variable. Use ${allowed.map((v) => `{{${v}}}`).join(", ")}.`,
        });
      }
    }
  });

type Values = z.infer<typeof schema>;

const defaults: Values = {
  mode: "users",
  topic: "",
  subject: "",
  text: "",
  html: "",
  replyTo: "",
};

// The server's field names, for its validation errors.
const fields = {
  topic: "topic",
  subject: "subject",
  text: "text",
  html: "html",
  reply_to: "replyTo",
} as const;

function Composer({ project }: { project: string }) {
  const id = useId();
  const client = useQueryClient();
  const topics = useAllTopicsQuery(project);
  const smtp = useAuthTemplatesQuery(project);
  const appName = useProject(project).data?.name ?? "";
  const ownEmail = useSession()?.account.email ?? "";
  const [chosen, setChosen] = useState<ChosenUser[]>([]);
  const [usersError, setUsersError] = useState<string | null>(null);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [pending, setPending] = useState<{
    values: Values;
    estimate: string;
  } | null>(null);
  const [created, setCreated] = useState<EmailSend | null>(null);
  const sendButton = useRef<HTMLButtonElement>(null);
  const searchId = `${id}-search`;
  const statusPanel = useRef<HTMLDivElement>(null);
  // Where focus goes when the confirm closes: the send's status, a field the server refused, or the Send button.
  const focusAfter = useRef<"status" | keyof Values | null>(null);

  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: defaults,
  });
  const { errors } = form.formState;
  const live = useWatch({ control: form.control });
  const mode = live.mode ?? "users";
  const topic: EmailTopic | undefined = topics.data?.find(
    (t) => t.key === live.topic,
  );
  const variables = mode === "topic" ? topicVariables : userVariables;

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    if (values.mode === "users" && chosen.length === 0) {
      setUsersError("Choose at least one user.");
      document.getElementById(searchId)?.focus();
      return;
    }
    if (values.mode === "users") {
      setPending({
        values,
        estimate: `It goes to ${usersText(chosen.length)} now, whether or not they subscribed to a topic.`,
      });
      return;
    }
    // The count of the topic as it is now, not as the page first read it.
    const fresh = (await topics.refetch()).data?.find(
      (t) => t.key === values.topic,
    );
    setPending({
      values,
      estimate: !fresh
        ? "It goes to the topic's subscribers."
        : fresh.subscriber_count === 0
          ? `No one is subscribed to ${fresh.name} yet, so no email goes out.`
          : `It goes to the ${subscribersText(fresh.subscriber_count)} of ${fresh.name}, as counted now. Anyone who unsubscribes before their copy goes out is skipped.`,
    });
  });

  const send = async () => {
    if (!pending) {
      return;
    }
    const { values } = pending;
    const body: SendEmailRequest = {
      ...(values.mode === "users"
        ? { user_ids: chosen.map((u) => u.id) }
        : { topic: values.topic }),
      subject: values.subject,
      text: values.text,
      ...(values.html !== "" ? { html: values.html } : {}),
      ...(values.replyTo.trim() !== ""
        ? { reply_to: values.replyTo.trim() }
        : {}),
    };
    try {
      const next = await createSend(project, body);
      setCreated(next);
      form.reset({ ...defaults, mode: values.mode });
      setChosen([]);
      focusAfter.current = "status";
      await client.invalidateQueries({ queryKey: sendsKey(project) });
    } catch (error) {
      setMessage(
        applyProblem(form, error, fields, (problem) =>
          problem.code === "email.send_limit_reached"
            ? { title: "Daily sending limit reached", body: problem.detail }
            : null,
        ),
      );
      const first =
        error instanceof OrvanoApiError &&
        error.code === "request.validation_failed"
          ? error.errors
              .map((e) => (fields as Record<string, keyof Values>)[e.field])
              .find((f) => f !== undefined)
          : undefined;
      focusAfter.current = first ?? null;
    }
  };

  return (
    <div className="flex flex-col gap-6">
      {smtp.data && !smtp.data.smtp_configured && (
        <div className="flex items-start gap-2 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
          <Info aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
          <p>
            Email cannot be sent until SMTP is set up for this project or the
            instance.{" "}
            <Link
              href={projectHref(emailNav.smtp.route, project)}
              className="font-medium underline"
            >
              Open the SMTP tab
            </Link>
          </p>
        </div>
      )}
      {created && (
        <div
          ref={statusPanel}
          tabIndex={-1}
          className="rounded-md border border-border bg-surface-subtle p-3 outline-none focus-visible:ring-2 focus-visible:ring-ring"
        >
          <CreatedSend
            project={project}
            send={created}
            onDismiss={() => {
              setCreated(null);
              sendButton.current?.focus();
            }}
          />
        </div>
      )}
      <div className="grid gap-6 lg:grid-cols-2">
        <form
          noValidate
          onSubmit={submit}
          aria-label="New email"
          className="flex min-w-0 flex-col gap-4"
        >
          <fieldset className="flex flex-col gap-2">
            <legend className="mb-2 text-small font-medium text-ink">
              Send to
            </legend>
            {(
              [
                ["users", "Users you pick"],
                ["topic", "A topic's subscribers"],
              ] as const
            ).map(([value, label]) => (
              <label
                key={value}
                className="flex items-center gap-2 text-small text-ink"
              >
                <input
                  type="radio"
                  value={value}
                  className="size-4 accent-primary"
                  {...form.register("mode", {
                    onChange: () => setUsersError(null),
                  })}
                />
                {label}
              </label>
            ))}
          </fieldset>

          {mode === "users" ? (
            <UserPicker
              project={project}
              chosen={chosen}
              error={usersError}
              inputId={searchId}
              onChange={(next) => {
                setChosen(next);
                setUsersError(null);
              }}
            />
          ) : topics.isPending ? (
            <MembersLoading label="Loading topics" />
          ) : topics.isError ? (
            <LoadFailed
              error={topics.error}
              retry={() => void topics.refetch()}
            />
          ) : topics.data.length === 0 ? (
            <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
              This project has no topics yet.{" "}
              <Link
                href={projectHref(emailNav.topics.route, project)}
                className="font-medium underline"
              >
                Create one in the Topics tab
              </Link>
            </p>
          ) : (
            <Field data-invalid={errors.topic ? true : undefined}>
              <FieldLabel htmlFor={`${id}-topic`}>Topic</FieldLabel>
              <Controller
                control={form.control}
                name="topic"
                render={({ field }) => (
                  <Select value={field.value} onValueChange={field.onChange}>
                    <SelectTrigger
                      id={`${id}-topic`}
                      ref={field.ref}
                      className="w-full"
                      aria-invalid={errors.topic ? true : undefined}
                      aria-describedby={`${id}-topic-error`}
                    >
                      <SelectValue placeholder="Choose a topic" />
                    </SelectTrigger>
                    <SelectContent>
                      {topics.data.map((t) => (
                        <SelectItem key={t.key} value={t.key}>
                          {t.name} ({subscribersText(t.subscriber_count)})
                        </SelectItem>
                      ))}
                    </SelectContent>
                  </Select>
                )}
              />
              <FieldError id={`${id}-topic-error`}>
                {errors.topic?.message}
              </FieldError>
            </Field>
          )}

          <TextField
            label="Subject"
            error={errors.subject}
            errorId={`${id}-subject-error`}
          >
            <Input
              id={`${id}-subject`}
              aria-invalid={errors.subject ? true : undefined}
              aria-describedby={`${id}-subject-error`}
              aria-required="true"
              autoComplete="off"
              {...form.register("subject")}
            />
          </TextField>
          <TextField
            label="Text"
            error={errors.text}
            errorId={`${id}-text-error`}
            help={{
              id: `${id}-text-help`,
              text: "The plain text part. Every email has one.",
            }}
          >
            <Textarea
              id={`${id}-text`}
              rows={8}
              aria-invalid={errors.text ? true : undefined}
              aria-describedby={`${id}-text-help ${id}-text-error`}
              aria-required="true"
              {...form.register("text")}
            />
          </TextField>
          <TextField
            label="HTML (optional)"
            error={errors.html}
            errorId={`${id}-html-error`}
            help={{
              id: `${id}-html-help`,
              text: "Leave it empty to send text only.",
            }}
          >
            <Textarea
              id={`${id}-html`}
              rows={8}
              spellCheck={false}
              className="font-mono text-mono-small"
              aria-invalid={errors.html ? true : undefined}
              aria-describedby={`${id}-html-help ${id}-html-error`}
              {...form.register("html")}
            />
          </TextField>
          <TextField
            label="Reply to (optional)"
            error={errors.replyTo}
            errorId={`${id}-reply-error`}
            help={{
              id: `${id}-reply-help`,
              text: "Where replies go. Leave it empty to use the From address.",
            }}
          >
            <Input
              id={`${id}-replyTo`}
              type="email"
              aria-invalid={errors.replyTo ? true : undefined}
              aria-describedby={`${id}-reply-help ${id}-reply-error`}
              autoComplete="off"
              spellCheck={false}
              {...form.register("replyTo")}
            />
          </TextField>

          <div className="flex flex-col gap-1">
            <h3 id={`${id}-vars`} className="text-small font-semibold text-ink">
              Variables
            </h3>
            <ul
              aria-labelledby={`${id}-vars`}
              className="flex flex-col gap-1 text-small text-ink-muted"
            >
              {variables.map((name) => (
                <li key={name}>
                  <code className="rounded-sm bg-surface-subtle px-1.5 py-0.5 font-mono text-mono-small text-ink">
                    {`{{${name}}}`}
                  </code>{" "}
                  {variableHelp[name]}
                </li>
              ))}
            </ul>
            {mode === "topic" && (
              <p className="text-small text-ink-muted">
                A part without {"{{unsubscribe_url}}"} gets an unsubscribe line
                added at its end.
              </p>
            )}
          </div>

          <FormAlert message={message} />
          <div>
            <Button ref={sendButton} type="submit">
              Send
            </Button>
          </div>
        </form>

        <Preview
          template={{
            subject: live.subject ?? "",
            html: live.html ?? "",
            text: live.text ?? "",
          }}
          values={{
            app_name: appName,
            email: chosen.find((u) => u.email)?.email ?? ownEmail,
            ...(mode === "topic"
              ? {
                  topic_name: topic?.name ?? "Topic name",
                  unsubscribe_url: sampleUnsubscribeUrl,
                }
              : {}),
          }}
          topic={mode === "topic"}
        />
      </div>

      <ConfirmDialog
        open={pending !== null}
        onOpenChange={(open) => !open && setPending(null)}
        title="Send this email?"
        description={pending?.estimate ?? ""}
        action="Send email"
        onConfirm={send}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          const target = focusAfter.current;
          focusAfter.current = null;
          if (target === "status") {
            statusPanel.current?.focus();
          } else if (target) {
            form.setFocus(target);
          } else {
            sendButton.current?.focus();
          }
        }}
      />
    </div>
  );
}

/**
 * Users by email (AC-27): a search through `auth_user.list`, each match a checkbox, and the chosen list with a remove
 * button each. At most 500.
 */
function UserPicker({
  project,
  chosen,
  error,
  inputId,
  onChange,
}: {
  project: string;
  chosen: ChosenUser[];
  error: string | null;
  inputId: string;
  onChange: (next: ChosenUser[]) => void;
}) {
  const id = useId();
  const [text, setText] = useState("");
  const [search, setSearch] = useState("");
  const results = useUserSearchQuery(project, search);
  const full = chosen.length >= maxRecipients;

  useEffect(() => {
    const timer = setTimeout(() => setSearch(text.trim()), 300);
    return () => clearTimeout(timer);
  }, [text]);

  const isChosen = (user: string) => chosen.some((u) => u.id === user);
  const toggle = (user: ChosenUser, on: boolean) =>
    onChange(
      on
        ? isChosen(user.id)
          ? chosen
          : [...chosen, user]
        : chosen.filter((u) => u.id !== user.id),
    );

  const found = results.data?.data ?? [];

  return (
    <div className="flex flex-col gap-3">
      <Field data-invalid={error ? true : undefined}>
        <FieldLabel htmlFor={inputId}>Find users by email</FieldLabel>
        <Input
          id={inputId}
          type="search"
          value={text}
          onChange={(event) => setText(event.target.value)}
          aria-invalid={error ? true : undefined}
          aria-describedby={`${id}-search-help ${id}-search-error`}
          autoComplete="off"
          spellCheck={false}
        />
        <FieldDescription id={`${id}-search-help`}>
          Type part of an address, then tick the users to send to. Up to{" "}
          {maxRecipients}.
        </FieldDescription>
        <FieldError id={`${id}-search-error`}>{error}</FieldError>
      </Field>

      <div aria-live="polite" className="flex flex-col gap-2">
        {search === "" ? null : results.isPending ? (
          <p className="text-small text-ink-muted">Searching…</p>
        ) : results.isError ? (
          <LoadFailed
            error={results.error}
            retry={() => void results.refetch()}
          />
        ) : found.length === 0 ? (
          <p className="text-small text-ink-muted">No users match.</p>
        ) : (
          <ul
            aria-label="Matching users"
            className="flex max-h-60 flex-col gap-1 overflow-auto rounded-md border border-border p-2"
          >
            {found.map((user) => {
              const checked = isChosen(user.id);
              const boxId = `${id}-user-${user.id}`;
              return (
                <li key={user.id} className="flex items-center gap-2">
                  <Checkbox
                    id={boxId}
                    checked={checked}
                    disabled={!checked && full}
                    onCheckedChange={(on) =>
                      toggle({ id: user.id, email: user.email }, on === true)
                    }
                  />
                  <label
                    htmlFor={boxId}
                    className="min-w-0 text-small break-all text-ink"
                  >
                    {user.email ?? (
                      <>
                        <span className="font-mono">{user.id}</span>{" "}
                        <span className="text-ink-muted">
                          (no email address, so it is skipped)
                        </span>
                      </>
                    )}
                  </label>
                </li>
              );
            })}
          </ul>
        )}
      </div>

      {chosen.length > 0 && (
        <div className="flex flex-col gap-1">
          <h3 id={`${id}-chosen`} className="text-small font-semibold text-ink">
            Chosen: {usersText(chosen.length)}
            {full && " (the most one send may have)"}
          </h3>
          <ul aria-labelledby={`${id}-chosen`} className="flex flex-wrap gap-2">
            {chosen.map((user) => (
              <li
                key={user.id}
                className="inline-flex items-center gap-1 rounded-sm bg-surface-subtle py-0.5 pr-0.5 pl-2 text-small text-ink"
              >
                <span className="break-all">{user.email ?? user.id}</span>
                <Button
                  type="button"
                  variant="ghost"
                  size="icon-sm"
                  className="size-6"
                  aria-label={`Remove ${user.email ?? user.id}`}
                  onClick={() => {
                    toggle(user, false);
                    document.getElementById(inputId)?.focus();
                  }}
                >
                  <X aria-hidden="true" />
                </Button>
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

/** The footer the server adds to a topic part without `{{unsubscribe_url}}` (spec 0054, "Rendering and the message"). */
function withFooter(template: Rendered): Rendered {
  const has = (part: string) => /\{\{ *unsubscribe_url *\}\}/.test(part);
  const text = has(template.text)
    ? template.text
    : `${template.text}\n\n--\nYou get this email because you subscribed to {{topic_name}}.\nUnsubscribe: {{unsubscribe_url}}\n`;
  let html = template.html;
  if (html !== "" && !has(html)) {
    const footer =
      '<p>You get this email because you subscribed to {{topic_name}}. <a href="{{unsubscribe_url}}">Unsubscribe</a></p>';
    const at = html.toLowerCase().lastIndexOf("</body>");
    html =
      at >= 0
        ? `${html.slice(0, at)}${footer}${html.slice(at)}`
        : html + footer;
  }
  return { subject: template.subject, html, text };
}

/** The live preview: sample values, the footer of a topic send, the HTML in a sandboxed frame, then the text. */
function Preview({
  template,
  values,
  topic,
}: {
  template: Rendered;
  values: Record<string, string>;
  topic: boolean;
}) {
  const id = useId();
  const source = topic ? withFooter(template) : template;
  const key = JSON.stringify([source, values]);
  const [shown, setShown] = useState(key);

  // The preview follows the fields, 300 ms after the last key.
  useEffect(() => {
    const timer = setTimeout(() => setShown(key), 300);
    return () => clearTimeout(timer);
  }, [key]);

  const preview = useMemo(() => {
    const [s, v] = JSON.parse(shown) as [Rendered, Record<string, string>];
    return render(s, v);
  }, [shown]);

  return (
    <section
      aria-labelledby={`${id}-preview`}
      className="flex min-w-0 flex-col gap-3"
    >
      <h3 id={`${id}-preview`} className="text-small font-semibold text-ink">
        Preview
      </h3>
      <p className="text-small text-ink-muted">
        With sample values: the project&apos;s name and the first chosen
        user&apos;s email{topic ? ", and a sample unsubscribe link" : ""}.
      </p>
      <dl className="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-3 text-small">
        <dt className="text-ink-muted">Subject</dt>
        <dd className="break-words text-ink">{preview.subject}</dd>
      </dl>
      {preview.html !== "" ? (
        <iframe
          title="Preview of the HTML part"
          sandbox=""
          srcDoc={previewDocument(preview.html)}
          className="h-80 w-full rounded-md border border-border bg-surface"
        />
      ) : (
        <p className="text-small text-ink-muted">
          No HTML part: the email is sent as text only.
        </p>
      )}
      <pre
        role="region"
        aria-label="Preview of the text part"
        tabIndex={0}
        className="max-h-64 min-h-16 overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small break-words whitespace-pre-wrap text-ink"
      >
        {preview.text}
      </pre>
    </section>
  );
}

/** The send just made, read again until it is done: its status, the counts and a way to put it away. */
function CreatedSend({
  project,
  send,
  onDismiss,
}: {
  project: string;
  send: EmailSend;
  onDismiss: () => void;
}) {
  const query = useSendQuery(project, send);
  const current = query.data;
  return (
    <div className="flex flex-col gap-2">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="flex flex-col gap-1">
          <h3 className="text-body font-semibold text-ink">
            Send <span className="font-mono text-mono-small">{current.id}</span>
          </h3>
          <p className="text-small text-ink-muted">{current.subject}</p>
        </div>
        <Button type="button" variant="ghost" size="sm" onClick={onDismiss}>
          Dismiss
        </Button>
      </div>
      <div role="status" className="flex flex-wrap items-center gap-3">
        <SendStatus status={current.status} />
        <RecipientCounts send={current} />
      </div>
      {current.error && (
        <p className="text-small text-ink">
          <span className="font-medium">Error: </span>
          {current.error}
        </p>
      )}
      {query.isError && query.error instanceof OrvanoApiError && (
        <p className="text-small text-ink-muted">
          The status could not be read again: {query.error.detail}
        </p>
      )}
    </div>
  );
}
