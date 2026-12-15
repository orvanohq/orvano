// Creates a static site, deploys two files to production through deploy_site and reads the status back,
// the way a coding agent ships a front end. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... node mcp-deploy-site.ts
// The token needs sites.read and sites.write.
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

async function call(
  name: string,
  args: Record<string, unknown> = {},
): Promise<Record<string, unknown>> {
  const result = await client.callTool({ name, arguments: args });
  if (result.isError) {
    const text = Array.isArray(result.content)
      ? result.content
          .map((block: { text?: string }) => block.text ?? "")
          .join("\n")
      : "";
    throw new Error(`${name} was refused:\n${text}`);
  }

  return (result.structuredContent ?? {}) as Record<string, unknown>;
}

// A site name is its address, unique on the whole server. An agent creates a site without environment values.
await call("create_site", { name: "launch-page", framework: "static" });

// Each file is a path and its content: text as it is, or base64 with encoding "base64" for anything binary.
const deployment = await call("deploy_site", {
  site: "launch-page",
  files: [
    {
      path: "index.html",
      content:
        '<!doctype html><html><head><link rel="stylesheet" href="/style.css"></head><body><h1>Hello</h1></body></html>',
    },
    { path: "style.css", content: "h1 { font-family: system-ui; }" },
  ],
  fallback: "index.html",
  promote: true,
});

const status = await call("get_deployment_status", {
  site: "launch-page",
  deployment: deployment["id"],
});
console.log(
  `${String(status["id"])} is ${String(status["status"])}, on production: ${String(status["production"])}`,
);

const site = await call("get_site", { site: "launch-page" });
console.log(`Live at ${String(site["url"])}`);

await client.close();
