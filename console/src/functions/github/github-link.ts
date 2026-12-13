import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";

import type {
  GitHubInstallation,
  SetFunctionGitHubLinkRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

import { functionKey, inProject } from "../functions";

/** The link query key of one function. */
export function linkKey(project: string, name: string) {
  return [...functionKey(project, name), "github-link"] as const;
}

/**
 * `function_github_link.get` (spec 0068, AC-14): the link, or `null` when the function has none (its `404`
 * `function_github_link.not_found` is that state, not an error).
 */
export function useLinkQuery(project: string, name: string, enabled: boolean) {
  return useQuery({
    queryKey: linkKey(project, name),
    queryFn: async ({ signal }) => {
      try {
        return await management.functionGithubLink.get(
          name,
          inProject(project, signal),
        );
      } catch (error) {
        if (
          error instanceof OrvanoApiError &&
          error.code === "function_github_link.not_found"
        ) {
          return null;
        }
        throw error;
      }
    },
    enabled,
    retry: false,
  });
}

/** Every installation of the App, all pages (AC-14). */
export function useAllInstallations(enabled: boolean) {
  return useQuery({
    queryKey: ["github-installations", "all"],
    queryFn: async ({ signal }) => {
      const all: GitHubInstallation[] = [];
      for await (const item of management.githubInstallation.listAll(
        {},
        { signal },
      )) {
        all.push(item);
      }
      return all;
    },
    enabled,
    retry: false,
  });
}

/** One installation's repositories, live from GitHub, with Load more (AC-14). */
export function useRepositories(installation: number | null) {
  return useInfiniteQuery({
    queryKey: ["github-repositories", installation],
    queryFn: ({ pageParam, signal }) =>
      management.githubRepository.list(
        installation ?? 0,
        pageParam ? { cursor: pageParam } : {},
        { signal },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    enabled: installation !== null,
    retry: false,
  });
}

/** The installation whose account owns the linked repository, for Change (AC-14); none when no account matches. */
export function installationOf(
  installations: readonly GitHubInstallation[],
  repository: string,
): GitHubInstallation | null {
  const owner = repository.split("/")[0]?.toLowerCase() ?? "";
  return installations.find((i) => i.account.toLowerCase() === owner) ?? null;
}

/** A GitHub address only when it is `https` (AC-14). */
export function safeGitHubUrl(url: string | null | undefined): string | null {
  return url && url.startsWith("https://") ? url : null;
}

export function setLink(
  project: string,
  name: string,
  body: SetFunctionGitHubLinkRequest,
) {
  return management.functionGithubLink.set(name, body, inProject(project));
}

export function removeLink(project: string, name: string) {
  return management.functionGithubLink.delete(name, inProject(project));
}

export function deployLink(project: string, name: string) {
  return management.functionGithubLink.deploy(name, inProject(project));
}
