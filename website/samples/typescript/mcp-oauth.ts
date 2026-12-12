// Signs an MCP client in to Orvano with OAuth, step by step with plain fetch, the way an MCP client does it for you:
// discovery, registration, PKCE, the browser consent and the token request. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com node mcp-oauth.ts
// It prints a link: open it, sign in to the console, pick a project and scopes, and allow access. The browser comes
// back to this script on 127.0.0.1, which trades the code for an agent token and lists the MCP tools with it.
import { createHash, randomBytes } from "node:crypto";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";

const url = process.env.ORVANO_URL;
if (!url) {
  console.error("Set ORVANO_URL to your Orvano server first.");
  process.exit(1);
}
const mcp = new URL("/mcp", url).href;

async function json(response: Response): Promise<Record<string, unknown>> {
  const body = (await response.json()) as Record<string, unknown>;
  if (!response.ok) {
    throw new Error(
      `${response.url} answered ${response.status}: ${JSON.stringify(body)}`,
    );
  }
  return body;
}

// 1. Discovery. A request with no token answers 401 and names the resource metadata document.
const challenge = await fetch(mcp, { method: "POST" });
const header = challenge.headers.get("www-authenticate") ?? "";
const resourceUrl = /resource_metadata="([^"]+)"/.exec(header)?.[1];
if (!resourceUrl) {
  throw new Error(`No resource_metadata in the challenge: ${header}`);
}
const resource = await json(await fetch(resourceUrl));
const [issuer] = resource["authorization_servers"] as string[];
const server = await json(
  await fetch(new URL("/.well-known/oauth-authorization-server", issuer)),
);

// 2. A loopback listener for the browser to come back to. Orvano accepts any port on 127.0.0.1 for a client that
// registered http://127.0.0.1/callback.
const back = Promise.withResolvers<URLSearchParams>();
const listener = createServer((request, response) => {
  const query = new URL(request.url ?? "/", "http://127.0.0.1").searchParams;
  response.end("You can close this tab and go back to the terminal.");
  back.resolve(query);
});
await new Promise<void>((resolve) => listener.listen(0, "127.0.0.1", resolve));
const port = (listener.address() as AddressInfo).port;
const redirectUri = `http://127.0.0.1:${port}/callback`;

// 3. Registration. A client that publishes a client metadata document uses its https URL as client_id instead.
const client = await json(
  await fetch(server["registration_endpoint"] as string, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      client_name: "Orvano OAuth sample",
      redirect_uris: ["http://127.0.0.1/callback"],
    }),
  }),
);
const clientId = client["client_id"] as string;

// 4. PKCE and state: S256 only. The verifier never leaves this process until the token request.
const verifier = randomBytes(32).toString("base64url");
const codeChallenge = createHash("sha256").update(verifier).digest("base64url");
const state = randomBytes(16).toString("base64url");

const authorize = new URL(server["authorization_endpoint"] as string);
authorize.search = new URLSearchParams({
  response_type: "code",
  client_id: clientId,
  redirect_uri: redirectUri,
  code_challenge: codeChallenge,
  code_challenge_method: "S256",
  state,
  scope: "database.read database.write",
  resource: resource["resource"] as string,
}).toString();
console.log(`Open this link to allow access:\n${authorize.href}`);

// 5. The browser returns with a code, or with error=access_denied when you deny. Check state and iss first.
const answer = await back.promise;
listener.close();
if (answer.get("state") !== state || answer.get("iss") !== server["issuer"]) {
  throw new Error("The answer does not belong to this sign in.");
}
const code = answer.get("code");
if (!code) {
  throw new Error(
    `Not allowed: ${answer.get("error")} ${answer.get("error_description") ?? ""}`,
  );
}

// 6. The token request. The code works once, for about a minute, and only with this verifier.
const token = await json(
  await fetch(server["token_endpoint"] as string, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({
      grant_type: "authorization_code",
      code,
      client_id: clientId,
      code_verifier: verifier,
      redirect_uri: redirectUri,
      resource: resource["resource"] as string,
    }),
  }),
);
const accessToken = token["access_token"] as string;
console.log(
  `Agent token with ${String(token["scope"])}, for ${String(token["expires_in"])} seconds.`,
);

// 7. The token is an ordinary agent token: list the MCP tools with it through the MCP client.
const transport = new StreamableHTTPClientTransport(new URL(mcp), {
  requestInit: { headers: { Authorization: `Bearer ${accessToken}` } },
});
const mcpClient = new Client({ name: "orvano-oauth-sample", version: "1.0.0" });
await mcpClient.connect(transport);
const { tools } = await mcpClient.listTools();
console.log(`Tools: ${tools.map((tool) => tool.name).join(", ")}`);
await mcpClient.close();
