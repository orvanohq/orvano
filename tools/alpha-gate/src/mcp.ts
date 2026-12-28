// An MCP client the way coding agents connect (spec 0040, AC-10, AC-13): the official TypeScript SDK over Streamable
// HTTP at <server>/mcp, with the agent token as a bearer token.

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";

import { StepFailure } from "./report.ts";

export interface ToolAnswer {
  readonly isError: boolean;
  readonly text: string;
  readonly structured: Record<string, unknown>;
}

/** One line per call, kept for the report. */
export interface CallRecord {
  readonly tool: string;
  readonly args: Record<string, unknown>;
  readonly isError: boolean;
  readonly summary: string;
}

export class Mcp {
  readonly calls: CallRecord[] = [];

  readonly #client: Client;
  readonly serverName: string;

  private constructor(client: Client, serverName: string) {
    this.#client = client;
    this.serverName = serverName;
  }

  static async connect(
    url: string,
    token: string,
    name = "orvano-alpha-gate",
  ): Promise<Mcp> {
    const transport = new StreamableHTTPClientTransport(new URL("/mcp", url), {
      requestInit: { headers: { Authorization: `Bearer ${token}` } },
    });
    const client = new Client({ name, version: "1.0.0" });
    await client.connect(transport);
    return new Mcp(client, client.getServerVersion()?.name ?? "");
  }

  async tools(): Promise<
    { name: string; description: string; inputSchema: unknown }[]
  > {
    const { tools } = await this.#client.listTools();
    return tools.map((t) => ({
      name: t.name,
      description: t.description ?? "",
      inputSchema: t.inputSchema,
    }));
  }

  async call(
    tool: string,
    args: Record<string, unknown> = {},
  ): Promise<ToolAnswer> {
    const result = await this.#client.callTool({ name: tool, arguments: args });
    const content: unknown[] = Array.isArray(result.content)
      ? result.content
      : [];
    const text = content
      .map((block) =>
        typeof block === "object" && block !== null && "text" in block
          ? String(block.text)
          : "",
      )
      .join("\n");
    const answer: ToolAnswer = {
      isError: result.isError === true,
      text,
      structured: (result.structuredContent ?? {}) as Record<string, unknown>,
    };
    this.calls.push({
      tool,
      args,
      isError: answer.isError,
      summary: text.length > 300 ? `${text.slice(0, 300)}...` : text,
    });
    return answer;
  }

  /** Calls and fails the step when the tool answers an error. */
  async ok(
    tool: string,
    args: Record<string, unknown> = {},
  ): Promise<Record<string, unknown>> {
    const answer = await this.call(tool, args);
    if (answer.isError) {
      throw new StepFailure(
        `The MCP tool ${tool} answered an error:\n${answer.text}`,
      );
    }
    return answer.structured;
  }

  close(): Promise<void> {
    return this.#client.close();
  }
}

/** The transcript the report carries for an MCP step. */
export function renderCalls(calls: readonly CallRecord[]): string {
  return calls
    .map(
      (c, i) =>
        `${i + 1}. \`${c.tool}\` ${JSON.stringify(c.args)} -> ${c.isError ? "error" : "ok"}: ${c.summary.replace(/\s+/g, " ")}`,
    )
    .join("\n");
}
