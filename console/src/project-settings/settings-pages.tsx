import { hasRole, useRole } from "@/auth/roles";
import { useProject } from "@/projects/projects";
import { Redirect } from "@/router/navigation";
import { pages } from "@/router/pages";
import { useGuardedProjectId } from "@/shell/project-guard";
import { projectHref } from "@/shell/project-id";

import { AgentTokensSection } from "./agent-tokens-section";
import { ApiKeysSection } from "./api-keys-section";
import { DeleteSection } from "./delete-section";
import { GeneralSection } from "./general-section";
import { MembersSection } from "./members-section";
import { PlatformsSection } from "./platforms-section";
import { SigningKeysSection } from "./signing-keys-section";

/**
 * Project Settings, one page per section (spec 0074, AC-23; the sections are spec 0012, 0013, 0016 and 0033). The guard
 * has loaded the project before any of these renders.
 */
export function GeneralPage() {
  const id = useGuardedProjectId();
  const project = useProject(id);
  return project.data ? <GeneralSection project={project.data} /> : null;
}

export function PlatformsPage() {
  return <PlatformsSection project={useGuardedProjectId()} />;
}

export function ApiKeysPage() {
  return <ApiKeysSection project={useGuardedProjectId()} />;
}

export function AgentTokensPage() {
  return <AgentTokensSection project={useGuardedProjectId()} />;
}

export function SigningKeysPage() {
  return <SigningKeysSection project={useGuardedProjectId()} />;
}

export function ProjectMembersPage() {
  return <MembersSection />;
}

/** Admins only: anyone else who opens the address is sent to General. */
export function DeletePage() {
  const id = useGuardedProjectId();
  const project = useProject(id);
  const role = useRole();
  if (role === null) {
    return null;
  }
  if (!hasRole(role, "admin")) {
    return <Redirect href={projectHref(pages.settings.path, id)} />;
  }
  return project.data ? <DeleteSection project={project.data} /> : null;
}
