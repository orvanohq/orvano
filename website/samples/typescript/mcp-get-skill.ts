// Reads an Orvano skill the way a coding agent does, with the official TypeScript MCP client: the get_skill tool,
// then the same skill as the resource orvano://skills/<name>. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... node mcp-get-skill.ts orvano-realtime
// Any agent token of the project reads the skills; they need no scope of their own.
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";

const url = process.env.ORVANO_URL;
const agentToken = process.env.ORVANO_TOKEN;
if (!url || !agentToken) {
  console.error(
    "Set ORVANO_URL and ORVANO_TOKEN (an agent token, ora_...) first.",
  );
  process.exit(1);
}

const name = process.argv[2] ?? "orvano-quickstart";

const transport = new StreamableHTTPClientTransport(new URL("/mcp", url), {
  requestInit: { headers: { Authorization: `Bearer ${agentToken}` } },
});
const client = new Client({ name: "orvano-sample", version: "1.0.0" });
await client.connect(transport);

// The tool answers the skill as JSON: name, description, uri, version and markdown.
const result = await client.callTool({
  name: "get_skill",
  arguments: { name },
});
const first = Array.isArray(result.content) ? result.content[0] : undefined;
if (result.isError || !first || first.type !== "text") {
  console.error(
    `get_skill refused: ${first?.type === "text" ? first.text : "no answer"}`,
  );
  process.exit(1);
}
const skill = JSON.parse(first.text) as { version: string; markdown: string };
console.log(`${name} for Orvano ${skill.version}`);

// The resource answers the same Markdown.
const { contents } = await client.readResource({
  uri: `orvano://skills/${name}`,
});
const text = contents[0] && "text" in contents[0] ? contents[0].text : "";
console.log(
  text === skill.markdown
    ? "The resource matches the tool."
    : "The resource differs.",
);
console.log(skill.markdown);

await client.close();
