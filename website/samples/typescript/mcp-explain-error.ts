// Makes a tool call fail, then asks Orvano why with explain_error, the way a coding agent debugs its own calls.
// Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... node mcp-explain-error.ts
// The token needs database.read and logs.read.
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

function textOf(content: unknown): string {
  return Array.isArray(content)
    ? content.map((block: { text?: string }) => block.text ?? "").join("\n")
    : "";
}

// A table that does not exist: the call is refused, and its text ends with the request ID.
const failed = await client.callTool({
  name: "query_rows",
  arguments: { database: "default", table: "no_such_table" },
});
const requestId = /Request ID: (req_[0-9a-z]+)/.exec(
  textOf(failed.content),
)?.[1];
if (!failed.isError || !requestId) {
  throw new Error("Expected a refused call with a request ID.");
}

// A call reaches the logs a second or two after it ends, so wait and try again on logs.request_not_found.
for (let attempt = 1; attempt <= 5; attempt++) {
  const explained = await client.callTool({
    name: "explain_error",
    arguments: { request_id: requestId },
  });
  if (!explained.isError) {
    const answer = (explained.structuredContent ?? {}) as {
      summary?: string;
      error?: { code: string; hint: string } | null;
    };
    console.log(answer.summary);
    console.log(`${answer.error?.code}: ${answer.error?.hint}`);
    break;
  }

  if (!textOf(explained.content).includes("logs.request_not_found")) {
    throw new Error(textOf(explained.content));
  }

  await new Promise((resolve) => setTimeout(resolve, 2000));
}

await client.close();
