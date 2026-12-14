import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import type {
  AgentActivityListParams,
  AgentToken,
  ProjectId,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** One page of the timeline (spec 0080, AC-12). */
export const activityPageSize = 50;

/** Every cached timeline of a project starts with this key. */
export function activityKey(project: string) {
  return ["agent-activity", project] as const;
}

/** `GET /v1/agent_activity`, newest first, 50 at a time, with the filters fixed for every Load more. */
export function useActivityQuery(
  project: string,
  params: Omit<AgentActivityListParams, "cursor" | "limit">,
  enabled = true,
) {
  return useInfiniteQuery({
    enabled,
    queryKey: [...activityKey(project), params],
    queryFn: ({ pageParam, signal }) =>
      management.agentActivity.list(
        {
          ...params,
          limit: activityPageSize,
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** How many tokens the agent filter lists at most: four pages of 50, newest first, any status. */
const choicePages = 4;

/** The agent filter's choices (spec 0080, AC-12): the project's newest 200 tokens, revoked and expired included. */
export function useAgentChoicesQuery(project: string) {
  return useQuery({
    queryKey: ["agent-choices", project],
    queryFn: async ({ signal }) => {
      const tokens: AgentToken[] = [];
      let cursor: string | null = null;
      for (let page = 0; page < choicePages; page++) {
        const answer = await management.agentToken.list(
          { status: "all", limit: 50, ...(cursor ? { cursor } : {}) },
          { signal, project: project as ProjectId },
        );
        tokens.push(...answer.data);
        cursor = answer.next_cursor;
        if (!cursor) {
          break;
        }
      }
      return tokens;
    },
    retry: false,
  });
}
