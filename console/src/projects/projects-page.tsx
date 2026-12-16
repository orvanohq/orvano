import { FolderPlus, Plus } from "lucide-react";

import type { Project } from "@orvano/management";
import { useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { PageHeader } from "@/components/page-header";
import { Button } from "@/components/ui/button";
import { LoadError } from "@/components/states/load-error";
import { projectsItem } from "@/shell/nav";

import { NewProjectDialog } from "./new-project-dialog";
import { SetupCheckNotice } from "@/setup-check/setup-check-notice";
import { UpdateNotice } from "@/updates/update-notice";
import { useProjectUsageList } from "@/overview/usage";

import {
  ProjectCard,
  ProjectCardsLoading,
  type CardUsage,
} from "./project-card";
import { useProjectsQuery } from "./projects";
import { Page } from "@/components/page";

const lead = "Dev and production are separate projects.";

/**
 * `/console/` (spec 0012, AC-15): the organization's projects as cards, newest first, 50 at a time. A developer or
 * admin also gets "New project". Each card shows its health and usage from one `project_usage.list` call per loaded
 * page (spec 0084, AC-19). No update banner or AI card yet: each comes with the feature that has its data.
 */
export function ProjectsPage() {
  const canCreate = hasRole(useRole(), "developer");
  const projects = useProjectsQuery();
  const [creating, setCreating] = useState(false);

  const rows = projects.data?.pages.flatMap((page) => page.data) ?? [];
  const allLoaded = projects.isSuccess && !projects.hasNextPage;
  const description = allLoaded
    ? `${rows.length} ${rows.length === 1 ? "project" : "projects"} on this instance. ${lead}`
    : lead;
  const newProject = canCreate && (
    <Button onClick={() => setCreating(true)}>
      <Plus aria-hidden="true" />
      New project
    </Button>
  );

  return (
    <Page width="form">
      <PageHeader
        title={projectsItem.title}
        description={description}
        actions={newProject}
      />
      <SetupCheckNotice />
      <UpdateNotice />
      {projects.isPending ? (
        <ProjectCardsLoading />
      ) : projects.isError ? (
        <LoadError
          error={projects.error}
          retry={() => void projects.refetch()}
        />
      ) : rows.length === 0 ? (
        <EmptyState
          icon={FolderPlus}
          title="No projects yet."
          action={newProject || undefined}
        >
          {canCreate
            ? "A project is one app's backend. Create one to get started."
            : "Ask a developer or an admin to create one."}
        </EmptyState>
      ) : (
        <>
          <ul
            aria-label="Projects"
            className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4"
          >
            {projects.data.pages.map((page) => (
              <ProjectPageCards
                key={page.data[0]?.id ?? "empty"}
                projects={page.data}
              />
            ))}
          </ul>
          {projects.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={projects.isFetchingNextPage}
                onClick={() => void projects.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </>
      )}
      {canCreate && (
        <NewProjectDialog open={creating} onOpenChange={setCreating} />
      )}
    </Page>
  );
}

/** One loaded page of cards and its one usage read (at most 50 IDs, under the list's 100). */
function ProjectPageCards({ projects }: { projects: Project[] }) {
  const usage = useProjectUsageList(projects.map((project) => project.id));
  const summaries = new Map(
    (usage.data?.data ?? []).map((summary) => [summary.project_id, summary]),
  );
  const cardUsage = (id: string): CardUsage =>
    usage.isPending
      ? { state: "loading" }
      : usage.isError
        ? { state: "failed" }
        : {
            state: "loaded",
            summary: summaries.get(id as Project["id"]) ?? null,
          };
  return projects.map((project) => (
    <ProjectCard
      key={project.id}
      project={project}
      usage={cardUsage(project.id)}
    />
  ));
}
