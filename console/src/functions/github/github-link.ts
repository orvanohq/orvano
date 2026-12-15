import { useQuery } from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";

import type { SetFunctionGitHubLinkRequest } from "@orvano/management";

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
