"use client";

import { hasRole, useRole } from "@/auth/roles";
import { PageHeader } from "@/components/page-header";
import { useProject } from "@/projects/projects";
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { AgentTokensSection } from "./agent-tokens-section";
import { ApiKeysSection } from "./api-keys-section";
import { DeleteSection } from "./delete-section";
import { GeneralSection } from "./general-section";
import { MembersSection } from "./members-section";
import { PlatformsSection } from "./platforms-section";
import { SigningKeysSection } from "./signing-keys-section";

const item = serviceNav.settings;

/**
 * `/console/project/settings/` (spec 0012, AC-17): General, Platforms, API keys (spec 0013), Agent tokens (spec 0033), Members (read only)
 * and, for an admin, Delete project. The guard has already loaded the project.
 */
export function SettingsPage() {
  const id = useGuardedProjectId();
  const project = useProject(id);
  const isAdmin = hasRole(useRole(), "admin");

  if (!project.data) {
    return null;
  }
  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader title={item.title} description={item.description} />
      <GeneralSection project={project.data} />
      <PlatformsSection project={id} />
      <ApiKeysSection project={id} />
      <AgentTokensSection project={id} />
      <SigningKeysSection project={id} />
      <MembersSection />
      {isAdmin && <DeleteSection project={project.data} />}
    </div>
  );
}
