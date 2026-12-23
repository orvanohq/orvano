import type { ProjectId } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { useProject } from "@/projects/projects";
import { Redirect, useSearch } from "@/router/navigation";
import { pages } from "@/router/pages";
import { useGuardedProjectId } from "@/shell/project-guard";
import { projectHref } from "@/shell/project-id";

import { ApiKeysSection } from "./api-keys-section";
import { DeleteSection } from "./delete-section";
import { ExportSection } from "./export/export-section";
import { GeneralSection } from "./general-section";
import { MembersSection } from "./members-section";
import { PlatformsSection } from "./platforms-section";
import { SigningKeysSection } from "./signing-keys-section";

/**
 * Project Settings, one page per section (spec 0074, AC-23; the sections are spec 0012, 0013 and 0016; the agent tokens moved to the AI area in spec 0080). The guard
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

/**
 * The old address of the agent token list (spec 0080, AC-10): only a redirect, with `replace` and the same query
 * string, to the AI area's Agents tab. The guard has already checked `?project=`.
 */
export function AgentTokensPage() {
  return <Redirect href={`${pages.ai.path}${useSearch()}`} />;
}

export function SigningKeysPage() {
  return <SigningKeysSection project={useGuardedProjectId()} />;
}

export function ProjectMembersPage() {
  return <MembersSection />;
}

/** Keyed by project: another project in the address drops the running export and its result (spec 0098). */
export function ExportPage() {
  const id = useGuardedProjectId();
  return <ExportSection key={id} project={id as ProjectId} />;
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
