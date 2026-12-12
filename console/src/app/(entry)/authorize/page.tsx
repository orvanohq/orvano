import type { Metadata } from "next";

import { AgentConsent } from "@/agent-authorize/agent-consent";

// Not a rail destination, so it sets its own title instead of reading nav.ts (spec 0063).
export const metadata: Metadata = { title: "Connect an agent" };

/** `/console/authorize/`: allow or deny an MCP client's OAuth sign in (spec 0063, AC-22). */
export default function AuthorizePage() {
  return <AgentConsent />;
}
