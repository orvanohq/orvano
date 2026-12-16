// Connects to Orvano's MCP server the way a coding agent does, with the official TypeScript MCP client, then creates a
// table, writes two rows and reads them back. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... node mcp-client.ts
// The token needs database.read, database.write and admin: without admin an agent works under the table permission
// rules, and a new table opens only after a person applies the plan set_table_permissions makes.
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

// Every tool answers JSON as structured content. A refusal comes back with isError set and a code and hint in its text.
async function call(
  name: string,
  args: Record<string, unknown> = {},
): Promise<Record<string, unknown>> {
  const result = await client.callTool({ name, arguments: args });
  if (result.isError) {
    const text = Array.isArray(result.content)
      ? result.content
          .map((block) => ("text" in block ? block.text : ""))
          .join("\n")
      : "";
    throw new Error(`${name} was refused:\n${text}`);
  }

  return (result.structuredContent ?? {}) as Record<string, unknown>;
}

const { tools } = await client.listTools();
console.log(`Tools: ${tools.map((tool) => tool.name).join(", ")}`);

const overview = await call("get_project_overview");
console.log(JSON.stringify(overview["next_steps"], null, 2));

// Plan first, read the warnings, then apply. dry_run: true would show the plan without storing it.
const plan = await call("plan_migration", {
  database: "default",
  description: "Add todos",
  operations: [
    { type: "create_table", table: "todos" },
    {
      type: "add_column",
      table: "todos",
      column: "title",
      column_type: "text",
      required: true,
    },
    {
      type: "add_column",
      table: "todos",
      column: "done",
      column_type: "boolean",
      required: true,
      default: false,
    },
  ],
});
console.log(
  `Planned ${String(plan["id"])} with warnings ${JSON.stringify(plan["warnings"])}`,
);
await call("apply_migration", {
  database: "default",
  migration_id: plan["id"],
});

await call("insert_rows", {
  database: "default",
  table: "todos",
  rows: [{ title: "Ship the MCP server" }, { title: "Write the docs" }],
});
const page = await call("query_rows", {
  database: "default",
  table: "todos",
  filter: "done.eq.false",
  sort: "title",
});
console.log(JSON.stringify(page["data"], null, 2));

await client.close();
