import { useQuery } from "@tanstack/react-query";
import type {
  AgentAuthorizationDecision,
  ApproveAgentAuthorizationRequest,
  ProjectId,
} from "@orvano/management";
import { OrvanoApiError } from "orvano";

import type { FormMessage } from "@/auth/form-problems";
import { management } from "@/lib/api/transport";
import { agentScopes, type AgentScope } from "@/ai/agents/agent-tokens";

/** The request waiting in this browser, read through its cookie (spec 0063, AC-10). Never cached across pages. */
export function useAgentAuthorization(enabled: boolean) {
  return useQuery({
    queryKey: ["agent-authorization"],
    queryFn: ({ signal }) => management.agentAuthorization.get({ signal }),
    enabled,
    retry: false,
    gcTime: 0,
    refetchOnWindowFocus: false,
  });
}

/** `POST /v1/agent_authorization/approve` in the chosen project. */
export function approve(
  project: string,
  body: ApproveAgentAuthorizationRequest,
): Promise<AgentAuthorizationDecision> {
  return management.agentAuthorization.approve(body, {
    project: project as ProjectId,
  });
}

/** `POST /v1/agent_authorization/deny`. */
export function deny(): Promise<AgentAuthorizationDecision> {
  return management.agentAuthorization.deny();
}

/**
 * The requested scopes the form starts with: those that are agent scopes, in their order, never `admin` (AC-22). A
 * requested scope Orvano does not know (`openid`) was already dropped by the server.
 */
export function initialScopes(requested: readonly string[]): AgentScope[] {
  const asked = new Set(requested);
  return agentScopes.filter((s) => s !== "admin" && asked.has(s));
}

/** What an `#error=` code from `/oauth/authorize` means (AC-8, steps 1 to 6). */
export function fragmentMessage(code: string): FormMessage {
  switch (code) {
    case "https_required":
      return {
        title: "This sign in needs HTTPS",
        body: "Orvano answers sign ins only over HTTPS. Ask whoever runs this Orvano to put it behind HTTPS, then start again from your app.",
      };
    case "invalid_client":
      return {
        title: "Orvano does not know this app",
        body: "The app sent a client ID Orvano has no record of. Start again from your app; it registers itself again.",
      };
    case "invalid_redirect_uri":
      return {
        title: "The app's return address does not match",
        body: "The app asked to return to an address it did not register. Orvano will not send a sign in there. Start again from your app.",
      };
    case "client_metadata_unavailable":
      return {
        title: "Orvano could not read the app's details",
        body: "The app's published client document could not be read or broke a rule. Try again in a moment, or start again from your app.",
      };
    case "temporarily_unavailable":
      return {
        title: "Too many sign ins right now",
        body: "Orvano is limiting sign ins from this network. Wait a while, then start again from your app.",
      };
    default:
      return {
        title: "This sign in request is not valid",
        body: "The app sent a request Orvano cannot use. Start again from your app.",
      };
  }
}

/** What a failed read or decision says, by its code; anything else falls back to the problem's own words. */
export function explain(error: unknown): FormMessage {
  if (error instanceof OrvanoApiError) {
    switch (error.code) {
      case "agent_authorization.not_found":
        return {
          title: "This sign in request has ended",
          body: "Start again from your app.",
        };
      case "agent_authorization.changed":
        return {
          title: "Another sign in started in this browser",
          body: "Nothing was approved. Reload this page to see which app is asking now, then answer again.",
        };
      case "agent_authorization.decided":
        return {
          title: "This sign in request was already answered",
          body: "It was approved or denied already. Start again from your app if you still need to connect it.",
        };
      default:
        return { title: error.detail, body: error.hint };
    }
  }
  return {
    title: "Orvano did not answer",
    body: "Check your connection and try again.",
  };
}
