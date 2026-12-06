"use client";

import { useQuery } from "@tanstack/react-query";

import type {
  AuthTemplate,
  AuthTemplateList,
  ProjectId,
  TestEmail,
  UpdateAuthTemplateRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of a project's auth email templates; every change replaces it. */
export function authTemplatesKey(project: string) {
  return ["auth-templates", project] as const;
}

/** `GET /v1/email/auth_templates` (spec 0017, AC-7): the four templates in order, and whether SMTP is set up. */
export function useAuthTemplatesQuery(project: string) {
  return useQuery({
    queryKey: authTemplatesKey(project),
    queryFn: ({ signal }) =>
      management.authTemplate.list({ signal, project: project as ProjectId }),
    retry: false,
  });
}

/** `PATCH /v1/email/auth_templates/{kind}`: only the fields sent change. */
export function saveAuthTemplate(
  project: string,
  kind: string,
  body: UpdateAuthTemplateRequest,
): Promise<AuthTemplate> {
  return management.authTemplate.update(kind, body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/email/auth_templates/{kind}`: back to the built in default. */
export function resetAuthTemplate(project: string, kind: string) {
  return management.authTemplate.reset(kind, {
    project: project as ProjectId,
  });
}

/** `POST /v1/email/auth_templates/{kind}/test`: sends the saved version to the caller's own account email. */
export function sendTemplateTest(
  project: string,
  kind: string,
): Promise<TestEmail> {
  return management.authTemplate.test(kind, { project: project as ProjectId });
}

/** Puts one changed template into the cached list, so the tabs and the editor follow. */
export function withTemplate(
  list: AuthTemplateList,
  template: AuthTemplate,
): AuthTemplateList {
  return {
    ...list,
    templates: list.templates.map((t) =>
      t.kind === template.kind ? template : t,
    ),
  };
}

/** The tab names of the four kinds. */
export const kindLabels: Record<string, string> = {
  verification: "Verification",
  magic_link: "Magic link",
  passcode: "Passcode",
  password_reset: "Password reset",
};
