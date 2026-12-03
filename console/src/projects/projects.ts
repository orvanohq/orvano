"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { z } from "zod";

import { apiFetch } from "@/lib/api/client";
import type { Page, ProjectBody } from "@/lib/api/types";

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
      apiFetch<Page<ProjectBody>>(
        pageParam
          ? `/projects?cursor=${encodeURIComponent(pageParam)}`
          : "/projects",
        { signal },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/**
 * Every project, walking every page of `GET /v1/projects` (spec 0014): the audit log names a row's project from it,
 * and a project not in it is shown as deleted. Its key sits under `projectsKey`, so a project change refreshes it.
 */
export function useAllProjects() {
  return useQuery({
    queryKey: [...projectsKey, "all"],
    queryFn: async ({ signal }) => {
      const all: ProjectBody[] = [];
      let cursor: string | null = null;
      do {
        const page: Page<ProjectBody> = await apiFetch<Page<ProjectBody>>(
          cursor
            ? `/projects?limit=200&cursor=${encodeURIComponent(cursor)}`
            : "/projects?limit=200",
          { signal },
        );
        all.push(...page.data);
        cursor = page.next_cursor;
      } while (cursor);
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
      apiFetch<ProjectBody>(`/projects/${encodeURIComponent(id)}`, { signal }),
    retry: false,
  });
}

/** `POST /v1/projects`. */
export function createProject(name: string) {
  return apiFetch<ProjectBody>("/projects", {
    method: "POST",
    body: { name },
  });
}

/** `PATCH /v1/projects/{id}` with a new name. */
export function renameProject(id: string, name: string) {
  return apiFetch<ProjectBody>(`/projects/${encodeURIComponent(id)}`, {
    method: "PATCH",
    body: { name },
  });
}

/** `DELETE /v1/projects/{id}`: final, admin only. */
export function deleteProject(id: string) {
  return apiFetch<void>(`/projects/${encodeURIComponent(id)}`, {
    method: "DELETE",
  });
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
