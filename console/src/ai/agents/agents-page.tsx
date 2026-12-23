import { hasRole, useRole } from "@/auth/roles";
import { ReadOnlyNote } from "@/components/read-only-note";
import { AiHeader } from "@/ai/ai-header";
import { Page } from "@/components/page";
import { StatusRegion } from "@/components/status-region";
import { useGuardedProjectId } from "@/shell/project-guard";

import { AgentTokensTable } from "./agent-tokens-table";
import { ConnectYourAiCard } from "./connect-card";

/**
 * `/console/project/ai/` (spec 0080, AC-8, AC-9, AC-11): the AI area's Agents tab, the Connect your AI card above the
 * project's connected agents. The guard has already loaded the project.
 */
export function AgentsPage() {
  const project = useGuardedProjectId();
  const canChange = hasRole(useRole(), "developer");
  return (
    <Page width="full">
      <AiHeader project={project} />
      <StatusRegion>
        {canChange ? (
          <ConnectYourAiCard project={project} />
        ) : (
          <ReadOnlyNote text="You have read access. Developers and admins connect agents, issue tokens and revoke them." />
        )}
        <AgentTokensTable project={project} />
      </StatusRegion>
    </Page>
  );
}
