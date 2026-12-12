"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type { Project, ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";

export const projectsKey = ["projects"] as const;

/** The cache key of one project, read by the guard, the top bar and Settings. */
export function projectKey(id: string) {
  return ["project", id] as const;
}

/** `GET /v1/projects`, 50 at a time, newest first (spec 0012, AC-2). */
export function useProjectsQuery() {
  return useInfiniteQuery({
    queryKey: projectsKey,
    queryFn: ({ pageParam, signal }) =>
      management.project.list({ cursor: pageParam ?? undefined }, { signal }),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/**
 * Every project, walking every page of `GET /v1/projects` (spec 0014): the audit log names a row's project from it,
 * and a project not in it is shown as deleted. Its key sits under `projectsKey`, so a project change refreshes it.
 */
export function useAllProjects(enabled = true) {
  return useQuery({
    queryKey: [...projectsKey, "all"],
    enabled,
    queryFn: async ({ signal }) => {
      const all: Project[] = [];
      for await (const project of management.project.listAll(
        { limit: 200 },
        { signal },
      )) {
        all.push(project);
      }
      return all;
    },
    retry: false,
  });
}

/** `GET /v1/projects/{id}`: one project, for the guard, the top bar and Settings. */
export function useProject(id: string) {
  return useQuery({
    queryKey: projectKey(id),
    queryFn: ({ signal }) =>
      management.project.get(id as ProjectId, { signal }),
    retry: false,
  });
}

/** `POST /v1/projects`. */
export function createProject(name: string) {
  return management.project.create({ name });
}

/** `PATCH /v1/projects/{id}` with a new name. */
export function renameProject(id: string, name: string) {
  return management.project.update(id as ProjectId, { name });
}

/** `DELETE /v1/projects/{id}`: final, admin only. */
export function deleteProject(id: string) {
  return management.project.delete(id as ProjectId);
}

// The server's name rule (spec 0012, "Name rules"), so most mistakes show before a request.
export const nameSchema = z
  .string()
  .trim()
  .min(1, "Enter a name.")
  .refine((v) => [...v].length <= 63, "Use at most 63 characters.")
  .refine(
    (v) => !/[\u0000-\u001f\u007f-\u009f]/.test(v),
    "A name cannot hold control characters.",
  );
