"use client";

import { useRouter } from "next/navigation";
import { Suspense, useEffect, type ReactNode } from "react";

import { ApiProblem } from "@/lib/api/client";
import { LoadFailed } from "@/members/members-table";
import { useProject } from "@/projects/projects";

import { useProjectId } from "./project-id";

/**
 * A project page renders nothing until its `?project=` id is valid and names a project that exists. A missing or
 * malformed id, or a project that is not found, replaces the address with `/console/` without a history entry
 * (spec 0003, AC-9; spec 0012, AC-16). Any other failure shows the shared error block.
 */
export function ProjectGuard({ children }: { children: ReactNode }) {
  return (
    <Suspense fallback={null}>
      <Guard>{children}</Guard>
    </Suspense>
  );
}

function Guard({ children }: { children: ReactNode }) {
  const project = useProjectId();
  const router = useRouter();

  useEffect(() => {
    if (project.status === "invalid") {
      router.replace("/");
    }
  }, [project.status, router]);

  return project.status === "valid" ? (
    <Exists id={project.id}>{children}</Exists>
  ) : null;
}

function Exists({ id, children }: { id: string; children: ReactNode }) {
  const project = useProject(id);
  const router = useRouter();
  const missing =
    project.error instanceof ApiProblem && project.error.status === 404;

  useEffect(() => {
    if (missing) {
      router.replace("/");
    }
  }, [missing, router]);

  if (project.isSuccess) {
    return children;
  }
  if (project.isError && !missing) {
    return (
      <div className="mx-auto w-full max-w-7xl">
        <LoadFailed
          error={project.error}
          retry={() => void project.refetch()}
        />
      </div>
    );
  }
  return null;
}

/** The id of the project page being shown. Only for components inside {@link ProjectGuard}, which checked it. */
export function useGuardedProjectId(): string {
  const project = useProjectId();
  if (project.status !== "valid") {
    throw new Error(
      "useGuardedProjectId is only for components inside ProjectGuard.",
    );
  }
  return project.id;
}
