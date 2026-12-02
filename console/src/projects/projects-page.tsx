"use client";

import { FolderPlus, Plus } from "lucide-react";
import { useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/empty-state";
import { PageHeader } from "@/components/page-header";
import { Button } from "@/components/ui/button";
import { LoadFailed } from "@/members/members-table";
import { projectsItem } from "@/shell/nav";

import { NewProjectDialog } from "./new-project-dialog";
import { ProjectCard, ProjectCardsLoading } from "./project-card";
import { useProjectsQuery } from "./projects";

const lead = "Dev and production are separate projects.";

/**
 * `/console/` (spec 0012, AC-15): the organization's projects as cards, newest first, 50 at a time. A developer or
 * admin also gets "New project". No usage numbers, health badge, update banner or AI card yet: each comes with the
 * feature that has its data.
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
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader
        title={projectsItem.title}
        description={description}
        actions={newProject}
      />
      {projects.isPending ? (
        <ProjectCardsLoading />
      ) : projects.isError ? (
        <LoadFailed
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
            {rows.map((project) => (
              <ProjectCard key={project.id} project={project} />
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
    </div>
  );
}
