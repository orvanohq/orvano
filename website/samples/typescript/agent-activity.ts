// Prints what agents changed through MCP in the project this folder is linked to, newest first, the same list the
// console's AI area shows on its Activity tab. Sign in with `orvano login` and link the folder with `orvano link`
// first, then run it with Node 26:  node agent-activity.ts
import { execFileSync } from "node:child_process";

// One change an agent made, as `orvano agent-activity list --json` prints it (the API's `AgentActivity`).
type AgentActivity = {
  occurred_at: string;
  agent: { id: string; name: string | null };
  mcp_tool: string | null;
  action: string;
  target: { type: string; id: string | null };
};

// `--via mcp` keeps only changes a tool call on /mcp made; `--via api` the ones an agent sent straight to the API.
const answer = JSON.parse(
  execFileSync(
    "orvano",
    ["agent-activity", "list", "--json", "--via", "mcp", "--limit", "50"],
    { encoding: "utf8" },
  ),
) as { data: AgentActivity[]; next_cursor: string | null };

if (answer.data.length === 0) {
  console.log("No agent changed anything through MCP yet.");
}
for (const entry of answer.data) {
  const agent = entry.agent.name ?? entry.agent.id;
  const target = entry.target.id
    ? `${entry.target.type} ${entry.target.id}`
    : entry.target.type;
  console.log(
    `${entry.occurred_at}  ${agent}  ${entry.mcp_tool}  ${entry.action}  ${target}`,
  );
}
if (answer.next_cursor) {
  console.log(
    `More: orvano agent-activity list --via mcp --cursor ${answer.next_cursor}`,
  );
}
