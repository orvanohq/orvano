import { useInfiniteQuery } from "@tanstack/react-query";

import type {
  AgentToken,
  AgentTokenId,
  CreateAgentTokenRequest,
  ProjectId,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/**
 * The scopes an agent token may hold (spec 0033): every key scope but `auth.forward_client_ip`, then `admin`, in the
 * order the server stores them (`AgentScopes.All`); the type check keeps it inside the generated request type. A Playwright test checks it against the contract.
 */
export const agentScopes = [
  "auth.read",
  "auth.write",
  "database.read",
  "database.write",
  "email.read",
  "email.write",
  "functions.read",
  "functions.write",
  "logs.read",
  "realtime.read",
  "realtime.write",
  "sites.read",
  "sites.write",
  "storage.read",
  "storage.write",
  "webhooks.read",
  "webhooks.write",
  "admin",
] as const satisfies readonly CreateAgentTokenRequest["scopes"][number][];

export type AgentScope = (typeof agentScopes)[number];

/** The scope that lets an agent skip every table permission rule. */
export const adminScope = "admin" satisfies AgentScope;

/** `live` (the default) or `all`, which also holds revoked and expired tokens. */
export type TokenFilter = "live" | "all";

/** The cache key of a project's agent tokens; every change invalidates `["agent-tokens", project]`. */
export function agentTokensKey(project: string, status?: TokenFilter) {
  return status
    ? (["agent-tokens", project, status] as const)
    : (["agent-tokens", project] as const);
}

/** `GET /v1/agent_tokens` for one project, newest first, 50 at a time (spec 0033, AC-4). */
export function useAgentTokensQuery(project: string, status: TokenFilter) {
  return useInfiniteQuery({
    queryKey: agentTokensKey(project, status),
    queryFn: ({ pageParam, signal }) =>
      management.agentToken.list(
        {
          ...(status === "all" ? { status: "all" } : {}),
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `POST /v1/agent_tokens`. The answer holds the token, shown this once. */
export function createAgentToken(
  project: string,
  body: CreateAgentTokenRequest,
) {
  return management.agentToken.create(body, { project: project as ProjectId });
}

/** `DELETE /v1/agent_tokens/{id}`: the agent's next call fails. */
export function revokeAgentToken(project: string, id: AgentTokenId) {
  return management.agentToken.revoke(id, { project: project as ProjectId });
}

/** The lifetime choices of the create dialog, in seconds; 8 hours comes first (AC-22). */
export const lifetimeChoices: { seconds: number; label: string }[] = [
  { seconds: 3600, label: "1 hour" },
  { seconds: 28800, label: "8 hours" },
  { seconds: 86400, label: "24 hours" },
  { seconds: 604800, label: "7 days" },
  { seconds: 2592000, label: "30 days" },
];

/** How a token shows in the table: `ora_…` and its last four characters. */
export function maskedToken(token: AgentToken): string {
  return `ora_…${token.secret_hint}`;
}

/** Why a token ended, in plain words. */
export const revokeReasons: Record<string, string> = {
  person: "Revoked by a person",
  agent: "Revoked by the agent",
  issuer_signed_out: "Ended when the issuer signed out everywhere",
  issuer_password_changed: "Ended when the issuer changed their password",
  issuer_password_reset: "Ended when the issuer's password was reset",
  issuer_deleted: "Ended when the issuer's account was deleted",
  issuer_removed: "Ended when the issuer left the organization",
  oauth_code_reused: "Ended because its sign in code was used twice",
};

/** The AI area's Activity tab filtered to one agent token (spec 0080, AC-9), for every role. */
export function activityHref(project: string, token: AgentToken): string {
  return `/project/ai/activity/?${new URLSearchParams({ project, agent: token.id }).toString()}`;
}

/** The name ending `orvano mcp` gives every session token it issues (spec 0072). */
export const localSuffix = " (orvano mcp)";

/** The name `orvano mcp` gives its session token when the editor sends no name of its own. */
export const localDefaultName = "orvano mcp";

/**
 * Where a token came from (spec 0063, AC-23; spec 0080, AC-9), in this order: an OAuth client it signed in through,
 * a local `orvano mcp` session (the editor is the name without its ending), else a person issued it.
 */
export type TokenSource =
  | { kind: "oauth"; client: NonNullable<AgentToken["oauth_client"]> }
  | { kind: "local"; editor: string }
  | { kind: "person" };

export function tokenSource(token: AgentToken): TokenSource {
  if (token.oauth_client !== null) {
    return { kind: "oauth", client: token.oauth_client };
  }
  // `orvano mcp` with no editor name calls its token just "orvano mcp" (spec 0072, `SessionToken.DefaultName`).
  if (token.name === localDefaultName) {
    return { kind: "local", editor: localDefaultName };
  }
  if (token.name.endsWith(localSuffix)) {
    const editor = token.name.slice(0, -localSuffix.length).trim();
    return { kind: "local", editor: editor === "" ? localDefaultName : editor };
  }
  return { kind: "person" };
}
