// Reads Orvano's MCP resources and prompts the way a coding agent does, with the official TypeScript MCP client:
// the project's config, its databases and one database's schema, a docs page found by search_docs, and the design_schema prompt. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... node mcp-resources-prompts.ts
// The token needs database.read for orvano://databases and orvano://databases/<name>/schema; the docs and the config need no scope of their own.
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

const transport = new StreamableHTTPClientTransport(new URL("/mcp", url), {
  requestInit: { headers: { Authorization: `Bearer ${agentToken}` } },
});
const client = new Client({ name: "orvano-sample", version: "1.0.0" });
await client.connect(transport);

// A resource answers one text block: JSON for the project resources, Markdown for a docs page.
async function read(uri: string): Promise<string> {
  const { contents } = await client.readResource({ uri });
  const first = contents[0];
  return first && "text" in first ? first.text : "";
}

const { resources } = await client.listResources();
console.log(
  `${resources.length} resources, the first: ${resources
    .slice(0, 3)
    .map((resource) => resource.uri)
    .join(", ")}`,
);

// Sections the token may not read are listed under omitted, with the scope they need.
const config = JSON.parse(await read("orvano://project/config")) as Record<
  string,
  unknown
>;
console.log(JSON.stringify(config["database"], null, 2));
console.log(JSON.stringify(config["omitted"] ?? [], null, 2));

// Every database of the project, default first, then one database's tables, rules and indexes.
const databases = JSON.parse(await read("orvano://databases")) as {
  data: { name: string; table_count: number }[];
};
for (const database of databases.data) {
  console.log(`${database.name}: ${database.table_count} tables`);
}
const schema = JSON.parse(await read("orvano://databases/default/schema")) as {
  tables: { name: string }[];
};
console.log(schema.tables.map((table) => table.name).join(", "));

// search_docs is a tool: it answers the best pages with a snippet, and each hit's uri is a resource.
const search = await client.callTool({
  name: "search_docs",
  arguments: { q: "row level security permissions", limit: 3 },
});
const hits = (
  (search.structuredContent ?? {}) as { results?: { uri: string }[] }
).results;
if (hits && hits[0]) {
  const page = await read(hits[0].uri);
  console.log(page.split("\n").slice(0, 5).join("\n"));
}

// A prompt is fixed text with your arguments filled in. It ends with the scopes this token lacks, if any.
const prompt = await client.getPrompt({
  name: "design_schema",
  arguments: { idea: "Recipes with photos and a shopping list." },
});
for (const message of prompt.messages) {
  if (message.content.type === "text") {
    console.log(message.content.text);
  }
}

await client.close();
