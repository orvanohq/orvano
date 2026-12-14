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
  return (
    <Page width="full">
      <AiHeader project={project} />
      <StatusRegion>
        <ConnectYourAiCard project={project} />
        <AgentTokensTable project={project} />
      </StatusRegion>
    </Page>
  );
}
