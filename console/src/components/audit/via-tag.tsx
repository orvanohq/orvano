import { Badge } from "@/components/ui/badge";

/**
 * How an agent's change reached Orvano (spec 0080, AC-13): "via MCP" when a tool call on `/mcp` made it, "via API" when
 * the agent called the API itself. Words, never colour alone; the tool's name is visible text where the row has room
 * for it (the sheets), and the badge's title only repeats it.
 */
export function ViaTag({ mcpTool }: { mcpTool: string | null }) {
  return mcpTool ? (
    <Badge variant="brand" title={`MCP tool ${mcpTool}`}>
      via MCP
    </Badge>
  ) : (
    <Badge variant="neutral">via API</Badge>
  );
}
