"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type {
  EmailTemplate,
  EmailTemplateSummary,
  EmailVariables,
  ProjectId,
  UpdateTemplateRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

import { tooManyVariables, variableProblem } from "./variables";

/** Every cached read of a project's app email templates starts with this key, so one change refreshes them all. */
export function emailTemplatesKey(project: string) {
  return ["email-templates", project] as const;
}

/** The cache key of one template. */
export function emailTemplateKey(project: string, key: string) {
  return [...emailTemplatesKey(project), "one", key] as const;
}

/** `GET /v1/email/templates` (spec 0056, AC-3): the project's templates by key, 50 at a time, for the Templates table. */
export function useEmailTemplatesQuery(project: string) {
  return useInfiniteQuery({
    queryKey: [...emailTemplatesKey(project), "pages"],
    queryFn: ({ pageParam, signal }) =>
      management.emailTemplate.list(
        { limit: 50, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/**
 * Every template of the project, for the Send tab's select: walks every page (a project has at most
 * `Email:Templates:MaxPerProject` templates, 200 by default).
 */
export function useAllEmailTemplatesQuery(project: string) {
  return useQuery({
    queryKey: [...emailTemplatesKey(project), "all"],
    queryFn: async ({ signal }) => {
      const all: EmailTemplateSummary[] = [];
      for await (const template of management.emailTemplate.listAll(
        { limit: 100 },
        { signal, project: project as ProjectId },
      )) {
        all.push(template);
      }
      return all;
    },
    retry: false,
  });
}

/** `GET /v1/email/templates/{key}` (AC-3): one template with its content. */
export function useEmailTemplateQuery(project: string, key: string | null) {
  return useQuery({
    queryKey: emailTemplateKey(project, key ?? ""),
    queryFn: ({ signal }) =>
      management.emailTemplate.get(key ?? "", {
        signal,
        project: project as ProjectId,
      }),
    enabled: key !== null && key !== "",
    retry: false,
  });
}

/** The text a template starts with when the "New template" dialog makes it; the editor opens next. */
export const starterText =
  "Hello,\n\nWrite your message here.\n\nThe {{app_name}} team";

/** `POST /v1/email/templates` (AC-1): a new template with the key and name, its subject the name. */
export function createEmailTemplate(
  project: string,
  key: string,
  name: string,
) {
  return management.emailTemplate.create(
    { key, name, subject: name, text: starterText },
    { project: project as ProjectId },
  );
}

/** `PATCH /v1/email/templates/{key}` (AC-3): only the changed fields; `null` clears the description or the HTML. */
export function updateEmailTemplate(
  project: string,
  key: string,
  body: UpdateTemplateRequest,
) {
  return management.emailTemplate.update(key, body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/email/templates/{key}` (AC-3). */
export function deleteEmailTemplate(project: string, key: string) {
  return management.emailTemplate.delete(key, {
    project: project as ProjectId,
  });
}

/** `POST /v1/email/templates/{key}/test` (AC-4): the saved template to the caller's own address. */
export function testEmailTemplate(
  project: string,
  key: string,
  variables: EmailVariables,
) {
  return management.emailTemplate.test(
    key,
    { variables },
    { project: project as ProjectId },
  );
}

/** The topic key rule, which template keys share (AC-1). */
export const templateKeyPattern = /^[a-z0-9][a-z0-9_-]{0,62}$/;

const controlCharacters = /[\u0000-\u001f\u007f]/;
// Line breaks are fine in a description, other control characters are not.
const controlExceptBreaks = /[\u0000-\u0009\u000b\u000c\u000e-\u001f\u007f]/;

const nameField = z
  .string()
  .trim()
  .min(1, "Enter a name.")
  .max(100, "A name has at most 100 characters.")
  .refine((v) => !controlCharacters.test(v), "Keep the name on one line.");

/** The "New template" dialog: the key and the name. */
export const newTemplateSchema = z.object({
  key: z
    .string()
    .trim()
    .min(1, "Enter a key.")
    .regex(
      templateKeyPattern,
      "Use lowercase letters, digits, _ and -, starting with a letter or digit, at most 63 characters.",
    ),
  name: nameField,
});

export type NewTemplateValues = z.infer<typeof newTemplateSchema>;

/** The editor's fields (AC-1, AC-2). */
export const templateSchema = z
  .object({
    name: nameField,
    description: z
      .string()
      .max(500, "A description has at most 500 characters.")
      .refine(
        (v) => !controlExceptBreaks.test(v),
        "Remove the control characters.",
      ),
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
  })
  .superRefine((values, ctx) => {
    for (const field of ["subject", "text", "html"] as const) {
      const problem = variableProblem(values[field], true);
      if (problem) {
        ctx.addIssue({ code: "custom", path: [field], message: problem });
      }
    }
    const tooMany = tooManyVariables(values.subject, values.text, values.html);
    if (tooMany) {
      ctx.addIssue({ code: "custom", path: ["text"], message: tooMany });
    }
  });

export type TemplateValues = z.infer<typeof templateSchema>;

export function templateValuesOf(template: EmailTemplate): TemplateValues {
  return {
    name: template.name,
    description: template.description ?? "",
    subject: template.subject,
    text: template.text,
    html: template.html ?? "",
  };
}

/** The `PATCH` body of the fields that changed: an emptied description or HTML is sent as `null`, which clears it. */
export function templatePatchOf(
  values: TemplateValues,
  template: EmailTemplate,
): UpdateTemplateRequest {
  const body: UpdateTemplateRequest = {};
  const name = values.name.trim();
  if (name !== template.name) {
    body.name = name;
  }
  const description = values.description.trim();
  if (description !== (template.description ?? "")) {
    body.description = description === "" ? null : description;
  }
  if (values.subject !== template.subject) {
    body.subject = values.subject;
  }
  if (values.text !== template.text) {
    body.text = values.text;
  }
  if (values.html !== (template.html ?? "")) {
    body.html = values.html === "" ? null : values.html;
  }
  return body;
}

const dayFormat = new Intl.DateTimeFormat("en-US", {
  month: "short",
  day: "numeric",
  year: "numeric",
});

/** A day in the browser's zone: "Dec 6, 2026". */
export function formatDay(iso: string): string {
  return dayFormat.format(new Date(iso));
}
