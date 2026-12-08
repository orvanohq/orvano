"use client";

import { PageHeader } from "@/components/page-header";
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { AuthTabs } from "./auth-tabs";
import { EmailTemplatesSection } from "./email-templates-section";
import { RecentEmailsSection } from "./recent-emails-section";

const item = serviceNav.auth;

/**
 * `/console/project/auth/emails/` (spec 0017, AC-20): the auth emails, an Auth tab (spec 0026) that moved off the
 * landing route when Users took it (spec 0027). The guard has already loaded the project.
 */
export function AuthPage() {
  const project = useGuardedProjectId();
  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader title={item.title} description={item.description} />
      <AuthTabs project={project} />
      <EmailTemplatesSection project={project} />
      <RecentEmailsSection project={project} />
    </div>
  );
}
