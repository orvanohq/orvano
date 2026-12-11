"use client";

import { useQuery } from "@tanstack/react-query";

import type {
  ProjectId,
  SmtpSettings,
  TestEmail,
  UpdateSmtpSettingsRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of a project's own SMTP settings; every change replaces it. */
export function projectSmtpKey(project: string) {
  return ["project-smtp", project] as const;
}

/** `GET /v1/email/project_smtp` (spec 0054, AC-21): the project's row, or `configured: false`. Never the password. */
export function useProjectSmtpQuery(project: string) {
  return useQuery({
    queryKey: projectSmtpKey(project),
    queryFn: ({ signal }) =>
      management.projectSmtpSettings.get({
        signal,
        project: project as ProjectId,
      }),
    retry: false,
  });
}

/** `PATCH /v1/email/project_smtp`: sends only the fields given; for `password`, `null` removes it. */
export function saveProjectSmtp(
  project: string,
  body: UpdateSmtpSettingsRequest,
): Promise<SmtpSettings> {
  return management.projectSmtpSettings.update(body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/email/project_smtp`: the project goes back to the instance's settings, if there are any. */
export function deleteProjectSmtp(project: string): Promise<void> {
  return management.projectSmtpSettings.delete({
    project: project as ProjectId,
  });
}

/** `POST /v1/email/project_smtp/test`: one email through the saved settings, to the caller's own account email. */
export function sendProjectSmtpTest(project: string): Promise<TestEmail> {
  return management.projectSmtpSettings.test({
    project: project as ProjectId,
  });
}

/** The answer of `GET` once the settings are removed. */
export const emptySmtpSettings: SmtpSettings = {
  configured: false,
  host: null,
  port: null,
  security: null,
  username: null,
  has_password: false,
  from_address: null,
  from_name: null,
  updated_at: null,
};
