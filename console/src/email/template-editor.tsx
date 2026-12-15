import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, Loader2, Trash2 } from "lucide-react";
import { Link, useRouter, useSearchParams } from "@/router/navigation";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { useForm, useWatch } from "react-hook-form";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import type { EmailTemplate } from "@orvano/management";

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
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { useProject } from "@/projects/projects";
import { emailNav } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";
import { usePaletteAction } from "@/palette/intent";

import { EmailPreview } from "./email-preview";
import { LeaveGuard } from "./leave-guard";
import { sampleUnsubscribeUrl } from "./sends";
import {
  deleteEmailTemplate,
  emailTemplateKey,
  emailTemplatesKey,
  templatePatchOf,
  templateSchema,
  templateValuesOf,
  testEmailTemplate,
  updateEmailTemplate,
  useEmailTemplateQuery,
  type TemplateValues,
} from "./templates";
import {
  BuiltInList,
  NotVariablesWarning,
  VariableInputs,
} from "./variable-inputs";
import {
  builtInVariables,
  customNames,
  notVariables,
  sampleOrPlaceholder,
  usesTopicOnly,
} from "./variables";

/**
 * One template's editor (spec 0056, AC-20), at `?key=`: name, description, subject, text and HTML with a live
 * sandboxed preview and a sample value per custom variable; Save (only the changed fields), "Send test to me" and a
 * confirmed Delete for developers and admins, read only for viewers. It asks before leaving with unsaved changes.
 */
export function TemplateEditor({ project }: { project: string }) {
  const key = useSearchParams().get("key");
  const query = useEmailTemplateQuery(project, key);
  const back = (
    <Link
      href={projectHref(emailNav.templates.route, project)}
      className="inline-flex items-center gap-1 self-start rounded-sm text-small font-medium text-ink-muted outline-none hover:text-ink focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
    >
      <ArrowLeft aria-hidden="true" className="size-4" />
      All templates
    </Link>
  );

  if (!key) {
    return <Missing back={back}>This address names no template.</Missing>;
  }
  if (query.isPending) {
    return (
      <div className="flex flex-col gap-4">
        {back}
        <TableSkeleton label="Loading the template" />
      </div>
    );
  }
  if (query.isError) {
    if (
      query.error instanceof OrvanoApiError &&
      query.error.code === "email.template_not_found"
    ) {
      return (
        <Missing back={back}>
          This project has no template with the key{" "}
          <code className="font-mono">{key}</code>. It may have been deleted.
        </Missing>
      );
    }
    return (
      <div className="flex flex-col gap-4">
        {back}
        <LoadError error={query.error} retry={() => void query.refetch()} />
      </div>
    );
  }
  return (
    <div className="flex flex-col gap-4">
      {back}
      <Editor key={query.data.id} project={project} template={query.data} />
    </div>
  );
}

function Missing({ back, children }: { back: ReactNode; children: ReactNode }) {
  return (
    <div className="flex flex-col gap-4">
      {back}
      <p className="rounded-md border border-border bg-surface-subtle p-3 text-body text-ink">
        {children}
      </p>
    </div>
  );
}

type TestResult =
  | { kind: "sent"; to: string | null }
  | { kind: "failed"; title: string; detail: string; hint: ReactNode };

const serverFields = {
  name: "name",
  description: "description",
  subject: "subject",
  text: "text",
  html: "html",
} as const;

function Editor({
  project,
  template,
}: {
  project: string;
  template: EmailTemplate;
}) {
  const id = useId();
  const client = useQueryClient();
  const router = useRouter();
  const canEdit = hasRole(useRole(), "developer");
  const ownEmail = useSession()?.account.email ?? "";
  const appName = useProject(project).data?.name ?? "";
  const smtp = useAuthTemplatesQuery(project);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [saved, setSaved] = useState(false);
  const [samples, setSamples] = useState<Record<string, string>>({});
  const [testing, setTesting] = useState(false);
  const [result, setResult] = useState<TestResult | null>(null);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const deleteButton = useRef<HTMLButtonElement>(null);
  // The command palette's Delete email template opens this same confirm (spec 0088).
  usePaletteAction("email.delete_template", () => setConfirmDelete(true), {
    enabled: canEdit,
    target: template.key,
  });

  const form = useForm<TemplateValues>({
    resolver: zodResolver(templateSchema),
    defaultValues: templateValuesOf(template),
  });
  const { errors, isSubmitting, isDirty } = form.formState;
  const live = useWatch({ control: form.control });
  const subject = live.subject ?? "";
  const text = live.text ?? "";
  const html = live.html ?? "";
  const names = customNames(subject, text, html);
  const topicOnly = usesTopicOnly(subject, text, html);
  const odd = notVariables(subject, text, html);

  // A save elsewhere (another tab) shows here, unless you are editing.
  useEffect(() => {
    if (!form.formState.isDirty) {
      form.reset(templateValuesOf(template));
    }
  }, [template, form]);

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setSaved(false);
    const body = templatePatchOf(values, template);
    try {
      // An empty PATCH is refused (AC-3): nothing changed, so there is nothing to send.
      const next =
        Object.keys(body).length > 0
          ? await updateEmailTemplate(project, template.key, body)
          : template;
      client.setQueryData(emailTemplateKey(project, template.key), next);
      await client.invalidateQueries({
        queryKey: emailTemplatesKey(project),
        predicate: (q) => q.queryKey[2] !== "one",
      });
      form.reset(templateValuesOf(next));
      setSaved(true);
    } catch (error) {
      setMessage(applyProblem(form, error, serverFields));
    }
  });

  const test = async () => {
    setResult(null);
    setTesting(true);
    try {
      const values = Object.fromEntries(
        names
          .filter((name) => (samples[name] ?? "") !== "")
          .map((name) => [name, samples[name]]),
      );
      const sent = await testEmailTemplate(project, template.key, values);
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
      } else if (error instanceof OrvanoApiError) {
        setResult({
          kind: "failed",
          title: error.detail,
          detail: "",
          hint: error.hint,
        });
      } else {
        setResult({
          kind: "failed",
          title:
            error instanceof OrvanoNetworkError
              ? "Could not reach Orvano"
              : "Something went wrong",
          detail: "",
          hint: "Try again.",
        });
      }
    } finally {
      setTesting(false);
    }
  };

  const passing = useRef(false);
  const remove = async () => {
    setProblem(null);
    try {
      await deleteEmailTemplate(project, template.key);
      client.removeQueries({
        queryKey: emailTemplateKey(project, template.key),
      });
      await client.invalidateQueries({ queryKey: emailTemplatesKey(project) });
      form.reset(form.getValues());
      passing.current = true;
      router.push(projectHref(emailNav.templates.route, project));
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  const smtpReady = smtp.data?.smtp_configured ?? true;
  const testReason = !smtpReady
    ? "SMTP is not set up yet."
    : isDirty
      ? "Save your changes first: the test sends the saved version."
      : null;

  const edited = () => setSaved(false);

  return (
    <SettingsSection
      id={`${id}-title`}
      title={template.name}
      description={`Template ${template.key}. Your code sends it by this key, which never changes.`}
      actions={
        canEdit && (
          <Button
            ref={deleteButton}
            variant="secondary"
            onClick={() => setConfirmDelete(true)}
          >
            <Trash2 aria-hidden="true" />
            Delete
          </Button>
        )
      }
    >
      {!canEdit && (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          Viewers can read templates. Developers and admins can change, test and
          delete them.
        </p>
      )}
      <ActionAlert problem={problem} />
      <div className="grid gap-6 lg:grid-cols-2">
        <form
          noValidate
          onSubmit={submit}
          aria-label={`Template ${template.key}`}
          className="flex min-w-0 flex-col gap-4"
        >
          <TextField
            label="Name"
            error={errors.name}
            errorId={`${id}-name-error`}
          >
            <Input
              id={`${id}-name`}
              readOnly={!canEdit}
              aria-invalid={errors.name ? true : undefined}
              aria-describedby={`${id}-name-error`}
              aria-required="true"
              autoComplete="off"
              {...form.register("name", { onChange: edited })}
            />
          </TextField>
          <TextField
            label="Description (optional)"
            error={errors.description}
            errorId={`${id}-description-error`}
          >
            <Textarea
              id={`${id}-description`}
              rows={2}
              readOnly={!canEdit}
              aria-invalid={errors.description ? true : undefined}
              aria-describedby={`${id}-description-error`}
              {...form.register("description", { onChange: edited })}
            />
          </TextField>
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
              aria-required="true"
              autoComplete="off"
              {...form.register("subject", { onChange: edited })}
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
              rows={10}
              readOnly={!canEdit}
              aria-invalid={errors.text ? true : undefined}
              aria-describedby={`${id}-text-help ${id}-text-error`}
              aria-required="true"
              {...form.register("text", { onChange: edited })}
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
              rows={10}
              readOnly={!canEdit}
              spellCheck={false}
              className="font-mono text-mono-small"
              aria-invalid={errors.html ? true : undefined}
              aria-describedby={`${id}-html-help ${id}-html-error`}
              {...form.register("html", { onChange: edited })}
            />
          </TextField>
          <NotVariablesWarning found={odd} />

          <div className="flex flex-col gap-1">
            <h3 id={`${id}-vars`} className="text-small font-semibold text-ink">
              Built in variables
            </h3>
            <BuiltInList names={builtInVariables} labelledBy={`${id}-vars`} />
            <p className="text-small text-ink-muted">
              {topicOnly
                ? "This template uses a topic variable, so it can only be sent to a topic."
                : "Any other name of a to z and _, such as {{order_id}}, is a variable of your own: each send gives its value."}
            </p>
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
              <span role="status" className="text-small text-ink-muted">
                {saved ? "Saved." : ""}
              </span>
            </div>
          )}
        </form>

        <div className="flex min-w-0 flex-col gap-6">
          <VariableInputs
            legend="Sample values"
            help="For the preview and the test email. A variable left empty shows as its name in brackets."
            names={names}
            values={samples}
            required={false}
            onChange={(name, value) =>
              setSamples((s) => ({ ...s, [name]: value }))
            }
          />
          <EmailPreview
            source={{ subject, text, html }}
            values={{
              app_name: appName,
              email: ownEmail,
              topic_name: "Sample topic",
              unsubscribe_url: sampleUnsubscribeUrl,
              ...sampleOrPlaceholder(names, samples),
            }}
            description="With your email, the project's name, a sample topic and the sample values. A topic send also adds an unsubscribe footer when the template has no {{unsubscribe_url}}."
          />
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
                  {testing ? "Sending…" : "Send test to me"}
                </Button>
                <span
                  id={`${id}-test-to`}
                  className="text-small text-ink-muted"
                >
                  {testReason ?? `To ${ownEmail}`}
                </span>
              </div>
              <p role="status" className="text-small text-ink empty:sr-only">
                {result?.kind === "sent"
                  ? `Sent. The mail server accepted the test email${result.to ? ` to ${result.to}` : ""}.`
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
        </div>
      </div>

      {canEdit && (
        <ConfirmDialog
          open={confirmDelete}
          onOpenChange={setConfirmDelete}
          title={`Delete the ${template.key} template?`}
          description="Your code can no longer send it by this key. Sends already made keep their copy and still go out."
          action="Delete template"
          destructive
          onConfirm={remove}
          onCloseAutoFocus={(event) => {
            if (deleteButton.current?.isConnected) {
              event.preventDefault();
              deleteButton.current.focus();
            }
          }}
        />
      )}
      <LeaveGuard
        dirty={canEdit && isDirty}
        passing={passing}
        description={`Your changes to the ${template.key} template are not saved. Leaving loses them.`}
      />
    </SettingsSection>
  );
}
