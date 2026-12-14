import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Info, X } from "lucide-react";
import { Link } from "@/router/navigation";
import { useEffect, useId, useRef, useState, type ChangeEvent } from "react";
import {
  Controller,
  useForm,
  useWatch,
  type UseFormRegister,
} from "react-hook-form";
import { z } from "zod";

import type {
  EmailSend,
  EmailTopic,
  SendEmailRequest,
} from "@orvano/management";
import { OrvanoApiError } from "orvano";

import { useAuthTemplatesQuery } from "@/auth-email/templates";
import {
  applyProblem,
  fieldsOf,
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
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { useProject } from "@/projects/projects";
import { emailNav } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

import { EmailPreview, withFooter } from "./email-preview";
import { RecipientCounts, SendStatus } from "./recent-sends";
import {
  createSend,
  maxRecipients,
  sampleUnsubscribeUrl,
  sendsKey,
  topicVariables,
  useSendQuery,
  useUserSearchQuery,
  userVariables,
  usersText,
  type ChosenUser,
} from "./sends";
import {
  emailTemplatesKey,
  useAllEmailTemplatesQuery,
  useEmailTemplateQuery,
} from "./templates";
import { subscribersText, useAllTopicsQuery } from "./topics";
import {
  BuiltInList,
  NotVariablesWarning,
  VariableInputs,
} from "./variable-inputs";
import {
  customNames,
  maxVariableValues,
  notVariables,
  sampleOrPlaceholder,
  tooManyVariables,
  valueProblem,
  variableProblem,
} from "./variables";

/**
 * Email, Send (spec 0054, AC-27; spec 0056, AC-20): one email to chosen users or to a topic's subscribers, written here
 * or from a template, with a value for each variable of your own, now or at a time up to 30 days ahead. A developer or
 * admin sees a sandboxed preview, confirms the recipient estimate and the time and then follows the send's status; a
 * viewer gets a note and reads the Recent sends below.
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

/** How far ahead a send may be scheduled (spec 0056, AC-9), and the least the picker starts at (AC-20). */
const maxAheadMs = 30 * 24 * 60 * 60 * 1000;
const leastAheadMs = 2 * 60 * 1000;

const schema = z
  .object({
    mode: z.enum(["users", "topic"]),
    topic: z.string(),
    source: z.enum(["write", "template"]),
    template: z.string(),
    subject: z.string(),
    text: z.string(),
    html: z.string().max(100_000, "The HTML has at most 100,000 characters."),
    replyTo: z
      .string()
      .trim()
      .max(254, "An email address has at most 254 characters.")
      .refine(
        (v) => v === "" || emailish(v),
        "Enter an email address, like support@example.com.",
      ),
    when: z.enum(["now", "later"]),
    sendAt: z.string(),
    // Holds the server's errors on `variables`; the values themselves live beside the form.
    variables: z.string(),
  })
  .superRefine((values, ctx) => {
    if (values.mode === "topic" && values.topic === "") {
      ctx.addIssue({
        code: "custom",
        path: ["topic"],
        message: "Choose a topic.",
      });
    }
    if (values.source === "template") {
      if (values.template === "") {
        ctx.addIssue({
          code: "custom",
          path: ["template"],
          message: "Choose a template.",
        });
      }
    } else {
      const subject =
        values.subject === ""
          ? "Enter a subject."
          : values.subject.length > 200
            ? "A subject has at most 200 characters."
            : /[\r\n]/.test(values.subject)
              ? "Keep the subject on one line."
              : null;
      if (subject) {
        ctx.addIssue({ code: "custom", path: ["subject"], message: subject });
      }
      const text =
        values.text === ""
          ? "Enter the text."
          : values.text.length > 50_000
            ? "The text has at most 50,000 characters."
            : null;
      if (text) {
        ctx.addIssue({ code: "custom", path: ["text"], message: text });
      }
      for (const field of ["subject", "text", "html"] as const) {
        const problem = variableProblem(values[field], values.mode === "topic");
        if (problem) {
          ctx.addIssue({ code: "custom", path: [field], message: problem });
        }
      }
      const tooMany = tooManyVariables(
        values.subject,
        values.text,
        values.html,
      );
      if (tooMany) {
        ctx.addIssue({ code: "custom", path: ["text"], message: tooMany });
      }
    }
    if (values.when === "later") {
      const at = parseLocal(values.sendAt);
      const now = Date.now();
      const message =
        at === null
          ? "Pick a date and time."
          : at <= now
            ? "Pick a time in the future."
            : at > now + maxAheadMs
              ? "A send can be scheduled at most 30 days ahead."
              : null;
      if (message) {
        ctx.addIssue({ code: "custom", path: ["sendAt"], message });
      }
    }
  });

type Values = z.infer<typeof schema>;

/** A `datetime-local` value read with the browser's own date rules, in its time zone; `null` when it is not one. */
function parseLocal(value: string): number | null {
  if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2})?$/.test(value)) {
    return null;
  }
  const at = new Date(value).getTime();
  return Number.isNaN(at) ? null : at;
}

/** A time as a `datetime-local` value in the browser's time zone, to the minute. */
function localValue(at: number): string {
  const d = new Date(at);
  const pad = (n: number) => String(n).padStart(2, "0");
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

/** The first whole minute at least 2 minutes from now: where the schedule picker starts (AC-20). */
function firstPickable(): number {
  const minute = 60 * 1000;
  return Math.ceil((Date.now() + leastAheadMs) / minute) * minute;
}

/** The browser's time zone, named beside the picker (spec 0056, "Console schedule"). */
const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone;

const whenFormat = new Intl.DateTimeFormat("en-US", {
  weekday: "short",
  month: "short",
  day: "numeric",
  year: "numeric",
  hour: "numeric",
  minute: "2-digit",
});

/** "Sat, Dec 12, 2026, 9:00 AM (Europe/Berlin)". */
function whenText(at: number): string {
  return `${whenFormat.format(new Date(at))} (${timeZone})`;
}

const defaults: Values = {
  mode: "users",
  topic: "",
  source: "write",
  template: "",
  subject: "",
  text: "",
  html: "",
  replyTo: "",
  when: "now",
  sendAt: "",
  variables: "",
};

// The server's field names, for its validation errors.
const fields = {
  topic: "topic",
  template: "template",
  subject: "subject",
  text: "text",
  html: "html",
  reply_to: "replyTo",
  send_at: "sendAt",
  variables: "variables",
} as const satisfies Record<string, keyof Values>;

function serverField(field: string): keyof Values | undefined {
  return field.startsWith("variables")
    ? "variables"
    : (fields as Record<string, keyof Values>)[field];
}

function Composer({ project }: { project: string }) {
  const id = useId();
  const client = useQueryClient();
  const topics = useAllTopicsQuery(project);
  const templates = useAllEmailTemplatesQuery(project);
  const smtp = useAuthTemplatesQuery(project);
  const appName = useProject(project).data?.name ?? "";
  const ownEmail = useSession()?.account.email ?? "";
  const [chosen, setChosen] = useState<ChosenUser[]>([]);
  const [usersError, setUsersError] = useState<string | null>(null);
  const [values, setValues] = useState<Record<string, string>>({});
  const [valueErrors, setValueErrors] = useState<Record<string, string>>({});
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [pending, setPending] = useState<{
    values: Values;
    variables: Record<string, string>;
    sendAt: number | null;
    title: string;
    estimate: string;
  } | null>(null);
  const [created, setCreated] = useState<EmailSend | null>(null);
  const sendButton = useRef<HTMLButtonElement>(null);
  const searchId = `${id}-search`;
  const statusPanel = useRef<HTMLDivElement>(null);
  const valuesId = `${id}-values`;
  // The bounds of the schedule picker, set when Schedule is chosen (AC-20: from 2 minutes to 30 days ahead).
  const [range, setRange] = useState<{ min: string; max: string } | null>(null);
  // Where focus goes when the confirm closes: the send's status, a field the server refused, or the Send button.
  const focusAfter = useRef<"status" | "values" | keyof Values | null>(null);

  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: defaults,
  });
  const { errors } = form.formState;
  const live = useWatch({ control: form.control });
  const mode = live.mode ?? "users";
  const source = live.source ?? "write";
  const when = live.when ?? "now";
  const topic: EmailTopic | undefined = topics.data?.find(
    (t) => t.key === live.topic,
  );
  const chosenTemplate = useEmailTemplateQuery(
    project,
    source === "template" && live.template ? live.template : null,
  );
  const template =
    source === "template" && chosenTemplate.data?.key === live.template
      ? chosenTemplate.data
      : undefined;
  const content =
    source === "template"
      ? {
          subject: template?.subject ?? "",
          text: template?.text ?? "",
          html: template?.html ?? "",
        }
      : {
          subject: live.subject ?? "",
          text: live.text ?? "",
          html: live.html ?? "",
        };
  const names =
    source === "template"
      ? (template?.variables ?? [])
      : customNames(content.subject, content.text, content.html);
  const odd =
    source === "write"
      ? notVariables(content.subject, content.text, content.html)
      : [];
  const builtIns = mode === "topic" ? topicVariables : userVariables;
  const topicOnlyTemplate =
    template !== undefined && template.topic_only && mode === "users";

  const setValue = (name: string, value: string) => {
    setValues((v) => ({ ...v, [name]: value }));
    setValueErrors((e) =>
      Object.fromEntries(Object.entries(e).filter(([n]) => n !== name)),
    );
    form.clearErrors("variables");
  };

  const submit = form.handleSubmit(async (form_) => {
    setMessage(null);
    if (form_.mode === "users" && chosen.length === 0) {
      setUsersError("Choose at least one user.");
      document.getElementById(searchId)?.focus();
      return;
    }
    if (form_.source === "template") {
      if (!template) {
        form.setError("template", {
          type: "load",
          message: chosenTemplate.isError
            ? "The template could not be read. Choose it again."
            : "The template is still loading. Try again in a moment.",
        });
        form.setFocus("template");
        return;
      }
      if (topicOnlyTemplate) {
        form.setError("template", {
          type: "topic",
          message:
            "This template uses a topic variable, so it can only be sent to a topic.",
        });
        form.setFocus("template");
        return;
      }
    }
    // Every variable the content uses needs a value (spec 0056, AC-7).
    const problems: Record<string, string> = {};
    for (const name of names) {
      const value = values[name] ?? "";
      const problem =
        value === "" ? `Enter a value for {{${name}}}.` : valueProblem(value);
      if (problem) {
        problems[name] = problem;
      }
    }
    const total = names.reduce((sum, n) => sum + (values[n] ?? "").length, 0);
    if (Object.keys(problems).length > 0 || total > maxVariableValues) {
      setValueErrors(problems);
      if (total > maxVariableValues) {
        form.setError("variables", {
          type: "size",
          message: `All values together have at most ${maxVariableValues.toLocaleString("en-US")} characters.`,
        });
      }
      focusValue(valuesId, names.find((n) => problems[n]) ?? names[0]);
      return;
    }
    const variables = Object.fromEntries(names.map((n) => [n, values[n]]));
    const sendAt = form_.when === "later" ? parseLocal(form_.sendAt) : null;
    const later = sendAt !== null ? ` on ${whenText(sendAt)}` : " now";
    const title = sendAt !== null ? "Schedule this email?" : "Send this email?";
    if (form_.mode === "users") {
      setPending({
        values: form_,
        variables,
        sendAt,
        title,
        estimate: `It goes to ${usersText(chosen.length)}${later}, whether or not they subscribed to a topic.`,
      });
      return;
    }
    // The count of the topic as it is now, not as the page first read it.
    const fresh = (await topics.refetch()).data?.find(
      (t) => t.key === form_.topic,
    );
    const estimate = !fresh
      ? `It goes to the topic's subscribers${later}.`
      : sendAt !== null
        ? `It goes${later} to the users subscribed to ${fresh.name} at that time: ${subscribersText(fresh.subscriber_count)} as counted now, so the number may change by then.`
        : fresh.subscriber_count === 0
          ? `No one is subscribed to ${fresh.name} yet, so no email goes out.`
          : `It goes to the ${subscribersText(fresh.subscriber_count)} of ${fresh.name}, as counted now. Anyone who unsubscribes before their copy goes out is skipped.`;
    setPending({ values: form_, variables, sendAt, title, estimate });
  });

  const send = async () => {
    if (!pending) {
      return;
    }
    const { values: v, variables, sendAt } = pending;
    const body: SendEmailRequest = {
      ...(v.mode === "users"
        ? { user_ids: chosen.map((u) => u.id) }
        : { topic: v.topic }),
      ...(v.source === "template"
        ? { template: v.template }
        : {
            subject: v.subject,
            text: v.text,
            ...(v.html !== "" ? { html: v.html } : {}),
          }),
      ...(Object.keys(variables).length > 0 ? { variables } : {}),
      ...(sendAt !== null ? { send_at: new Date(sendAt).toISOString() } : {}),
      ...(v.replyTo.trim() !== "" ? { reply_to: v.replyTo.trim() } : {}),
    };
    try {
      const next = await createSend(project, body);
      setCreated(next);
      form.reset({
        ...defaults,
        mode: v.mode,
        source: v.source,
        template: v.template,
      });
      setChosen([]);
      setValues({});
      setValueErrors({});
      focusAfter.current = "status";
      await client.invalidateQueries({ queryKey: sendsKey(project) });
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "email.template_not_found"
      ) {
        form.setError("template", {
          type: "server",
          message: "This template no longer exists. Choose another.",
        });
        focusAfter.current = "template";
        void client.invalidateQueries({
          queryKey: emailTemplatesKey(project),
        });
        return;
      }
      setMessage(
        applyProblem(
          form,
          error,
          fieldsOf<Values>(error, serverField),
          (problem) =>
            problem.code === "email.send_limit_reached"
              ? { title: "Daily sending limit reached", body: problem.detail }
              : null,
        ),
      );
      const first =
        error instanceof OrvanoApiError &&
        error.code === "request.validation_failed"
          ? error.errors.map((e) => serverField(e.field)).find((f) => f)
          : undefined;
      focusAfter.current = first === "variables" ? "values" : (first ?? null);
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
          <Choice
            legend="Send to"
            name="mode"
            register={form.register}
            options={[
              ["users", "Users you pick"],
              ["topic", "A topic's subscribers"],
            ]}
            onChange={() => {
              setUsersError(null);
              form.clearErrors("template");
            }}
          />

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
            <TableSkeleton label="Loading topics" />
          ) : topics.isError ? (
            <LoadError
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

          <Choice
            legend="Content"
            name="source"
            register={form.register}
            options={[
              ["write", "Write"],
              ["template", "Use a template"],
            ]}
            onChange={() => {
              setValueErrors({});
              form.clearErrors(["template", "variables"]);
            }}
          />

          {source === "template" ? (
            templates.isPending ? (
              <TableSkeleton label="Loading templates" />
            ) : templates.isError ? (
              <LoadError
                error={templates.error}
                retry={() => void templates.refetch()}
              />
            ) : templates.data.length === 0 ? (
              <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
                This project has no templates yet.{" "}
                <Link
                  href={projectHref(emailNav.templates.route, project)}
                  className="font-medium underline"
                >
                  Create one in the Templates tab
                </Link>
              </p>
            ) : (
              <Field
                data-invalid={
                  errors.template || topicOnlyTemplate ? true : undefined
                }
              >
                <FieldLabel htmlFor={`${id}-template`}>Template</FieldLabel>
                <Controller
                  control={form.control}
                  name="template"
                  render={({ field }) => (
                    <Select
                      value={field.value}
                      onValueChange={(next) => {
                        field.onChange(next);
                        setValueErrors({});
                        form.clearErrors("variables");
                      }}
                    >
                      <SelectTrigger
                        id={`${id}-template`}
                        ref={field.ref}
                        className="w-full"
                        aria-invalid={
                          errors.template || topicOnlyTemplate
                            ? true
                            : undefined
                        }
                        aria-describedby={`${id}-template-error`}
                      >
                        <SelectValue placeholder="Choose a template" />
                      </SelectTrigger>
                      <SelectContent>
                        {templates.data.map((t) => (
                          <SelectItem key={t.key} value={t.key}>
                            {t.name} ({t.key})
                          </SelectItem>
                        ))}
                      </SelectContent>
                    </Select>
                  )}
                />
                <FieldError id={`${id}-template-error`}>
                  {errors.template?.message ??
                    (topicOnlyTemplate
                      ? "This template uses a topic variable, so it can only be sent to a topic."
                      : undefined)}
                </FieldError>
                {chosenTemplate.isError && !errors.template && (
                  <LoadError
                    error={chosenTemplate.error}
                    retry={() => void chosenTemplate.refetch()}
                  />
                )}
              </Field>
            )
          ) : (
            <>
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
              <NotVariablesWarning found={odd} />
            </>
          )}

          <div id={valuesId} className="flex flex-col gap-2">
            <VariableInputs
              legend="Values"
              help="Every variable of your own needs a value. Each recipient gets the same values."
              names={names}
              values={values}
              errors={valueErrors}
              required
              onChange={setValue}
            />
            {errors.variables?.message && (
              <p role="alert" className="text-small text-danger">
                {errors.variables.message}
              </p>
            )}
          </div>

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
            <BuiltInList names={builtIns} labelledBy={`${id}-vars`} />
            <p className="text-small text-ink-muted">
              Any other name of a to z and _, such as {"{{order_id}}"}, is a
              variable of your own and gets a value above.
            </p>
            {mode === "topic" && (
              <p className="text-small text-ink-muted">
                A part without {"{{unsubscribe_url}}"} gets an unsubscribe line
                added at its end.
              </p>
            )}
          </div>

          <Choice
            legend="When"
            name="when"
            register={form.register}
            options={[
              ["now", "Send now"],
              ["later", "Schedule"],
            ]}
            onChange={(event) => {
              if (event.target.value === "later") {
                const start = firstPickable();
                setRange({
                  min: localValue(start),
                  max: localValue(Date.now() + maxAheadMs),
                });
                if (!form.getValues("sendAt")) {
                  form.setValue("sendAt", localValue(start));
                }
              }
            }}
          />
          {when === "later" && (
            <TextField
              label="Send at"
              error={errors.sendAt}
              errorId={`${id}-send-at-error`}
              help={{
                id: `${id}-send-at-help`,
                text: `In your time zone, ${timeZone}. Up to 30 days ahead; you can cancel it until then.`,
              }}
            >
              <Input
                id={`${id}-sendAt`}
                type="datetime-local"
                min={range?.min}
                max={range?.max}
                aria-invalid={errors.sendAt ? true : undefined}
                aria-describedby={`${id}-send-at-help ${id}-send-at-error`}
                aria-required="true"
                className="w-fit"
                {...form.register("sendAt")}
              />
            </TextField>
          )}

          <FormAlert message={message} />
          <div>
            <Button ref={sendButton} type="submit">
              {when === "later" ? "Schedule" : "Send"}
            </Button>
          </div>
        </form>

        {source === "template" && live.template && !template ? (
          chosenTemplate.isPending ? (
            <TableSkeleton label="Loading the template" />
          ) : null
        ) : (
          <EmailPreview
            source={mode === "topic" ? withFooter(content) : content}
            values={{
              app_name: appName,
              email: chosen.find((u) => u.email)?.email ?? ownEmail,
              ...(mode === "topic"
                ? {
                    topic_name: topic?.name ?? "Topic name",
                    unsubscribe_url: sampleUnsubscribeUrl,
                  }
                : {}),
              ...sampleOrPlaceholder(names, values),
            }}
            description={`With sample values: the project's name and the first chosen user's email${mode === "topic" ? ", and a sample unsubscribe link" : ""}, then the values you give.`}
          />
        )}
      </div>

      <ConfirmDialog
        open={pending !== null}
        onOpenChange={(open) => !open && setPending(null)}
        title={pending?.title ?? "Send this email?"}
        description={pending?.estimate ?? ""}
        action={pending?.sendAt != null ? "Schedule email" : "Send email"}
        onConfirm={send}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          const target = focusAfter.current;
          focusAfter.current = null;
          if (target === "status") {
            statusPanel.current?.focus();
          } else if (target === "values") {
            focusValue(valuesId, null);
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

/** Focuses the value input of `name` in the values box, or its first one. */
function focusValue(box: string, name: string | null) {
  document
    .getElementById(box)
    ?.querySelector<HTMLInputElement>(
      name ? `[data-variable="${name}"]` : "[data-variable]",
    )
    ?.focus();
}

/** A choice of a few options as radio buttons in a fieldset, its legend naming it. */
function Choice<N extends "mode" | "source" | "when">({
  legend,
  name,
  register,
  options,
  onChange,
}: {
  legend: string;
  name: N;
  register: UseFormRegister<Values>;
  options: readonly (readonly [Values[N], string])[];
  onChange: (event: ChangeEvent<HTMLInputElement>) => void;
}) {
  return (
    <fieldset className="flex flex-col gap-2">
      <legend className="mb-2 text-small font-medium text-ink">{legend}</legend>
      {options.map(([value, label]) => (
        <label
          key={value}
          className="flex items-center gap-2 text-small text-ink"
        >
          <input
            type="radio"
            value={value}
            className="size-4 accent-primary"
            {...register(name, { onChange })}
          />
          {label}
        </label>
      ))}
    </fieldset>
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
          <LoadError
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
