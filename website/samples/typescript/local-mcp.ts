// Starts `orvano mcp` the way an editor does and lists the tools, with the official TypeScript MCP client over stdio.
// Sign in and link the folder first (orvano login, orvano link), then run it from that folder with Node 26:
// node local-mcp.ts
// No token appears here: orvano mcp issues its own session token from your CLI login and revokes it when this exits.
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";

const transport = new StdioClientTransport({
  command: "orvano",
  args: ["mcp"],
  // orvano mcp writes its status lines to stderr; stdout carries only MCP messages.
  stderr: "inherit",
});
const client = new Client({
  name: "orvano-sample",
  title: "Orvano sample",
  version: "1.0.0",
});
await client.connect(transport);

const { tools } = await client.listTools();
for (const tool of tools) {
  console.log(`${tool.name}: ${tool.title ?? tool.description ?? ""}`);
}

const overview = await client.callTool({
  name: "get_project_overview",
  arguments: {},
});
console.log(
  JSON.stringify(overview.structuredContent ?? overview.content, null, 2),
);

// Closing the client closes stdin: orvano mcp revokes its session token and exits.
await client.close();
