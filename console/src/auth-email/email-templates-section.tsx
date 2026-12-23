import { emailNav } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";
import { announce } from "@/palette/store";
import { ReadOnlyNote } from "@/components/read-only-note";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Info, Loader2 } from "lucide-react";
import { Link } from "@/router/navigation";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { useForm, useWatch } from "react-hook-form";
import { z } from "zod";

import type { AuthTemplate, AuthTemplateList } from "@orvano/management";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { hasRole, useRole } from "@/auth/roles";
import { useSession } from "@/auth/session";
import { TextField } from "@/auth/text-field";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Textarea } from "@/components/ui/textarea";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { useProject } from "@/projects/projects";

import { previewDocument, render, sampleValues } from "./render";
import {
  authTemplatesKey,
  kindLabels,
  resetAuthTemplate,
  saveAuthTemplate,
  sendTemplateTest,
  useAuthTemplatesQuery,
  withTemplate,
} from "./templates";

/**
 * Auth, Email templates (spec 0017, AC-20): the four auth emails, each with its fields, its variables, a live preview
 * with sample values, Save, Reset to default and a test send to your own account email. A viewer reads only.
 */
export function EmailTemplatesSection({ project }: { project: string }) {
  const id = useId();
  const query = useAuthTemplatesQuery(project);
  const canChange = hasRole(useRole(), "developer");

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Email templates"
      description="The four emails Orvano sends when your users sign up, sign in or reset a password. Sent through the project's SMTP settings, or the instance's when the project has none."
    >
      {!canChange && (
        <ReadOnlyNote text="You have read access. Developers and admins change the emails and send tests." />
      )}
      {query.isPending ? (
        <TableSkeleton label="Loading email templates" />
      ) : query.isError ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : (
        <TemplateTabs project={project} list={query.data} />
      )}
    </SettingsSection>
  );
}

function SmtpNotice({ project }: { project: string }) {
  return (
    <div className="flex items-start gap-2 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
      <Info aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
      <p>
        Auth emails cannot be sent until SMTP is set up for this project or the
        instance.{" "}
        <Link
          href={projectHref(emailNav.smtp.route, project)}
          className="font-medium underline"
        >
          Open the project&apos;s SMTP settings
        </Link>
      </p>
    </div>
  );
}

function TemplateTabs({
  project,
  list,
}: {
  project: string;
  list: AuthTemplateList;
}) {
  const [kind, setKind] = useState(list.templates[0]?.kind ?? "verification");
  const [dirty, setDirty] = useState(false);
  const [pending, setPending] = useState<string | null>(null);
  const tabs = useRef<HTMLDivElement>(null);

  const choose = (next: string) => {
    if (next === kind) {
      return;
    }
    if (dirty) {
      setPending(next);
      return;
    }
    setKind(next);
  };

  return (
    <div className="flex flex-col gap-4">
      {!list.smtp_configured && <SmtpNotice project={project} />}
      <Tabs value={kind} onValueChange={choose}>
        <TabsList ref={tabs} aria-label="Auth emails">
          {list.templates.map((t) => (
            <TabsTrigger key={t.kind} value={t.kind}>
              {kindLabels[t.kind] ?? t.kind}
              {t.customized && (
                <Badge variant="brand" className="ml-1">
                  Customized
                </Badge>
              )}
            </TabsTrigger>
          ))}
        </TabsList>
        {list.templates.map((t) => (
          <TabsContent key={t.kind} value={t.kind}>
            {t.kind === kind && (
              <TemplateEditor
                project={project}
                template={t}
                smtpConfigured={list.smtp_configured}
                onDirtyChange={setDirty}
              />
            )}
          </TabsContent>
        ))}
      </Tabs>
      <ConfirmDialog
        open={pending !== null}
        onOpenChange={(open) => !open && setPending(null)}
        title="Discard unsaved changes?"
        description={`Your changes to the ${kindLabels[kind] ?? kind} email are not saved. Switching loses them.`}
        action="Discard changes"
        destructive
        // A tab opens when it gets focus, so focus goes to the open one, never back to the one that asked.
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          tabs.current
            ?.querySelector<HTMLElement>('[role="tab"][data-state="active"]')
            ?.focus();
        }}
        onConfirm={async () => {
          if (pending) {
            setDirty(false);
            setKind(pending);
          }
        }}
      />
    </div>
  );
}

const schema = z.object({
  subject: z
    .string()
    .min(1, "Enter a subject.")
    .max(200, "A subject has at most 200 characters.")
    .refine((v) => !/[\r\n]/.test(v), "Keep the subject on one line."),
  html: z
    .string()
    .min(1, "Enter the HTML.")
    .max(100_000, "The HTML has at most 100,000 characters."),
  text: z
    .string()
    .min(1, "Enter the text.")
    .max(50_000, "The text has at most 50,000 characters."),
});

type Values = z.infer<typeof schema>;

type TestResult =
  | { kind: "sent"; to: string }
  | { kind: "failed"; title: string; detail: string; hint: ReactNode };

function TemplateEditor({
  project,
  template,
  smtpConfigured,
  onDirtyChange,
}: {
  project: string;
  template: AuthTemplate;
  smtpConfigured: boolean;
  onDirtyChange: (dirty: boolean) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const canEdit = hasRole(useRole(), "developer");
  const email = useSession()?.account.email ?? "";
  const appName = useProject(project).data?.name ?? "";
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [saved, setSaved] = useState(false);
  const [confirmReset, setConfirmReset] = useState(false);
  const [testing, setTesting] = useState(false);
  const [result, setResult] = useState<TestResult | null>(null);
  const resetButton = useRef<HTMLButtonElement>(null);
  const label = kindLabels[template.kind] ?? template.kind;

  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: {
      subject: template.subject,
      html: template.html,
      text: template.text,
    },
  });
  const { errors, isSubmitting, isDirty } = form.formState;
  const live = useWatch({ control: form.control });
  const [preview, setPreview] = useState(() =>
    render(template, sampleValues(template.kind, appName, email)),
  );

  // A reload of the list (after a reset) shows the new version, unless you are editing.
  useEffect(() => {
    if (!form.formState.isDirty) {
      form.reset({
        subject: template.subject,
        html: template.html,
        text: template.text,
      });
    }
  }, [template.subject, template.html, template.text, form]);

  useEffect(() => onDirtyChange(isDirty), [isDirty, onDirtyChange]);
  useEffect(() => () => onDirtyChange(false), [onDirtyChange]);

  // The preview follows the fields, 300 ms after the last key.
  useEffect(() => {
    const timer = setTimeout(
      () =>
        setPreview(
          render(
            {
              subject: live.subject ?? "",
              html: live.html ?? "",
              text: live.text ?? "",
            },
            sampleValues(template.kind, appName, email),
          ),
        ),
      300,
    );
    return () => clearTimeout(timer);
  }, [live.subject, live.html, live.text, template.kind, appName, email]);

  const apply = (next: AuthTemplate) => {
    client.setQueryData<AuthTemplateList>(authTemplatesKey(project), (list) =>
      list ? withTemplate(list, next) : list,
    );
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setSaved(false);
    const dirty = form.formState.dirtyFields;
    try {
      const next = await saveAuthTemplate(project, template.kind, {
        ...(dirty.subject ? { subject: values.subject } : {}),
        ...(dirty.html ? { html: values.html } : {}),
        ...(dirty.text ? { text: values.text } : {}),
      });
      form.reset({ subject: next.subject, html: next.html, text: next.text });
      apply(next);
      setSaved(true);
    } catch (error) {
      setMessage(
        applyProblem(form, error, {
          subject: "subject",
          html: "html",
          text: "text",
        }),
      );
    }
  });

  const reset = async () => {
    setMessage(null);
    try {
      await resetAuthTemplate(project, template.kind);
      await client.invalidateQueries({ queryKey: authTemplatesKey(project) });
      setSaved(false);
      announce("The built in default is back.");
    } catch (error) {
      setMessage(problemMessage(error));
    }
  };

  const test = async () => {
    setResult(null);
    setTesting(true);
    try {
      const sent = await sendTemplateTest(project, template.kind);
      setResult({ kind: "sent", to: sent.to });
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "email.send_failed"
      ) {
        setResult({
          kind: "failed",
          title: "The test email could not be sent",
          detail: error.detail,
          hint: error.hint,
        });
      } else {
        const m = problemMessage(error);
        setResult({ kind: "failed", title: m.title, detail: "", hint: m.body });
      }
    } finally {
      setTesting(false);
    }
  };

  const testReason = !smtpConfigured
    ? "SMTP is not set up yet."
    : isDirty
      ? "Save your changes first: the test sends the saved version."
      : null;

  return (
    <div className="grid gap-6 lg:grid-cols-2">
      <form
        noValidate
        onSubmit={submit}
        aria-label={`${label} email`}
        className="flex min-w-0 flex-col gap-3"
      >
        <TextField
          label="Subject"
          error={errors.subject}
          errorId={`${id}-subject-error`}
        >
          <Input
            id={`${id}-subject`}
            readOnly={!canEdit}
            aria-invalid={errors.subject ? true : undefined}
            aria-describedby={`${id}-subject-error`}
            autoComplete="off"
            {...form.register("subject", { onChange: () => setSaved(false) })}
          />
        </TextField>
        <TextField
          label="HTML"
          error={errors.html}
          errorId={`${id}-html-error`}
        >
          <Textarea
            id={`${id}-html`}
            rows={14}
            readOnly={!canEdit}
            spellCheck={false}
            className="font-mono text-mono-small"
            aria-invalid={errors.html ? true : undefined}
            aria-describedby={`${id}-html-error`}
            {...form.register("html", { onChange: () => setSaved(false) })}
          />
        </TextField>
        <TextField
          label="Text"
          error={errors.text}
          errorId={`${id}-text-error`}
        >
          <Textarea
            id={`${id}-text`}
            rows={8}
            readOnly={!canEdit}
            spellCheck={false}
            className="font-mono text-mono-small"
            aria-invalid={errors.text ? true : undefined}
            aria-describedby={`${id}-text-error`}
            {...form.register("text", { onChange: () => setSaved(false) })}
          />
        </TextField>
        <div className="flex flex-col gap-1">
          <h3 id={`${id}-vars`} className="text-small font-semibold text-ink">
            Variables
          </h3>
          <ul aria-labelledby={`${id}-vars`} className="flex flex-wrap gap-2">
            {template.variables.map((v) => (
              <li
                key={v.name}
                className="rounded-sm bg-surface-subtle px-2 py-0.5 font-mono text-mono-small text-ink"
              >
                {`{{${v.name}}}`}
                {v.required && (
                  <span className="ml-1 font-sans text-ink-muted">
                    (required)
                  </span>
                )}
              </li>
            ))}
          </ul>
        </div>
        <FormAlert message={message} />
        {canEdit && (
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" disabled={isSubmitting || !isDirty}>
              {isSubmitting && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Save
            </Button>
            {template.customized && (
              <Button
                ref={resetButton}
                type="button"
                variant="secondary"
                onClick={() => setConfirmReset(true)}
              >
                Reset to default
              </Button>
            )}
            <span role="status" className="text-small text-ink-muted">
              {saved ? "Saved." : ""}
            </span>
          </div>
        )}
        {canEdit && (
          <div className="flex flex-col gap-2 border-t border-border pt-3">
            <div className="flex flex-wrap items-center gap-3">
              <Button
                type="button"
                variant="secondary"
                disabled={testing || testReason !== null}
                aria-describedby={`${id}-test-to`}
                onClick={() => void test()}
              >
                {testing && (
                  <Loader2 aria-hidden="true" className="animate-spin" />
                )}
                {testing ? "Sending…" : "Send test email"}
              </Button>
              <span id={`${id}-test-to`} className="text-small text-ink-muted">
                {testReason ?? `To ${email}`}
              </span>
            </div>
            <p role="status" className="text-small text-ink empty:sr-only">
              {result?.kind === "sent"
                ? `Sent. The mail server accepted the test email to ${result.to}.`
                : ""}
            </p>
            <div role="alert" className="empty:sr-only">
              {result?.kind === "failed" && (
                <div className="flex flex-col gap-2 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
                  <p className="font-semibold">{result.title}</p>
                  {result.detail && (
                    <pre className="font-mono text-mono-small break-words whitespace-pre-wrap">
                      {result.detail}
                    </pre>
                  )}
                  {result.hint && <p>{result.hint}</p>}
                </div>
              )}
            </div>
          </div>
        )}
        {template.customized && (
          <ConfirmDialog
            open={confirmReset}
            onOpenChange={setConfirmReset}
            title={`Reset the ${label} email?`}
            description="Your version is deleted and the built in default is used again for every email sent from now on."
            action="Reset to default"
            destructive
            onConfirm={reset}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              resetButton.current?.focus();
            }}
          />
        )}
      </form>
      <section
        aria-labelledby={`${id}-preview`}
        className="flex min-w-0 flex-col gap-3"
      >
        <h3 id={`${id}-preview`} className="text-small font-semibold text-ink">
          Preview
        </h3>
        <p className="text-small text-ink-muted">
          With sample values: your email, the project&apos;s name and a sample{" "}
          {template.kind === "passcode" ? "code" : "link"}.
        </p>
        <dl className="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-3 text-small">
          <dt className="text-ink-muted">Subject</dt>
          <dd className="break-words text-ink">{preview.subject}</dd>
        </dl>
        <iframe
          title={`Preview of the ${label} email`}
          sandbox=""
          srcDoc={previewDocument(preview.html)}
          className="h-96 w-full rounded-md border border-border bg-surface"
        />
        <pre
          aria-label={`Text of the ${label} email`}
          tabIndex={0}
          className="max-h-64 overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small break-words whitespace-pre-wrap text-ink"
        >
          {preview.text}
        </pre>
      </section>
    </div>
  );
}

function problemMessage(error: unknown): FormMessage {
  if (error instanceof OrvanoApiError) {
    return { title: error.detail, body: error.hint };
  }
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  return { title: "Something went wrong", body: "Try again." };
}
