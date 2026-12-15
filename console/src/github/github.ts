import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import type { GitHubInstallation } from "@orvano/management";

import { management } from "@/lib/api/transport";

/**
 * The GitHub App's installations and repositories, shared by the function and the site link forms (spec 0068, AC-14;
 * spec 0090, AC-10).
 */

/** Every installation of the App, all pages. */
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

/** One installation's repositories, live from GitHub, with Load more. */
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

/** The installation whose account owns a linked repository, for Change; none when no account matches. */
export function installationOf(
  installations: readonly GitHubInstallation[],
  repository: string,
): GitHubInstallation | null {
  const owner = repository.split("/")[0]?.toLowerCase() ?? "";
  return installations.find((i) => i.account.toLowerCase() === owner) ?? null;
}

/** A GitHub address only when it is `https` (spec 0068, AC-14; spec 0090, AC-10). */
export function safeGitHubUrl(url: string | null | undefined): string | null {
  return url && url.startsWith("https://") ? url : null;
}
