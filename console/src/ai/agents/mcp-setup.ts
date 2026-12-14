import { useQuery } from "@tanstack/react-query";

import { management } from "@/lib/api/transport";

/** The cache key of the instance's MCP setup; it changes only with the server's settings. */
export const mcpSetupKey = ["mcp-setup"] as const;

/** `GET /v1/mcp_setup` (spec 0080, AC-6): whether `/mcp` and its browser sign in are on, and the addresses. */
export function useMcpSetupQuery() {
  return useQuery({
    queryKey: mcpSetupKey,
    queryFn: ({ signal }) => management.mcpSetup.get({ signal }),
    staleTime: 5 * 60_000,
    retry: false,
  });
}
