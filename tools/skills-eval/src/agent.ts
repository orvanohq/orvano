// The agent (spec 0081, AC-5, AC-8, AC-13): the pinned Claude Code CLI, headless in the work folder, its stream read
// line by line. Every line is parsed first and only then redacted, string by string, so redaction never breaks JSON.

import { readFileSync } from "node:fs";
import { join } from "node:path";

import { run } from "./exec.ts";
import type { Redactor } from "./redact.ts";
import type { Caps } from "./scenario.ts";

/** `claude auth status` answers JSON with `loggedIn`; anything else counts as not signed in. */
export async function claudeSignedIn(
  claude: string,
  env: Readonly<Record<string, string>>,
  cwd: string,
): Promise<boolean> {
  try {
    const ran = await run(claude, ["auth", "status"], {
      cwd,
      env,
      timeoutMs: 60_000,
    });
    const start = ran.out.indexOf("{");
    return (
      start >= 0 &&
      record(JSON.parse(ran.out.slice(start)) as unknown).loggedIn === true
    );
  } catch {
    return false;
  }
}

export interface AgentPin {
  readonly claudeCode: string;
  readonly model: string;
}

export function readPin(toolRoot: string): AgentPin {
  const json = JSON.parse(
    readFileSync(join(toolRoot, "agent.json"), "utf8"),
  ) as Record<string, unknown>;
  const claudeCode = json.claude_code;
  const model = json.model;
  if (
    typeof claudeCode !== "string" ||
    !/^\d+\.\d+\.\d+$/.test(claudeCode) ||
    typeof model !== "string" ||
    model === ""
  ) {
    throw new Error(
      "tools/skills-eval/agent.json needs claude_code (x.y.z) and model",
    );
  }
  return { claudeCode, model };
}

/** `claude --version` prints `2.1.345 (Claude Code)`; answers the version or null. */
export async function claudeVersion(
  claude: string,
  env: Readonly<Record<string, string>>,
  cwd: string,
): Promise<string | null> {
  try {
    const ran = await run(claude, ["--version"], {
      cwd,
      env,
      timeoutMs: 60_000,
    });
    return /^(\d+\.\d+\.\d+)/.exec(ran.out.trim())?.[1] ?? null;
  } catch {
    return null;
  }
}

export function agentArgs(model: string, caps: Caps): string[] {
  return [
    "-p",
    "--model",
    model,
    "--output-format",
    "stream-json",
    "--verbose",
    "--max-turns",
    String(caps.turns),
    "--max-budget-usd",
    caps.usd.toFixed(2),
    "--permission-mode",
    "bypassPermissions",
    "--disallowedTools",
    "WebFetch,WebSearch",
    "--mcp-config",
    ".mcp.json",
    "--strict-mcp-config",
    "--setting-sources",
    "project",
    "--no-session-persistence",
  ];
}

/** Redacts every string inside a parsed JSON value. */
export function redactJson(value: unknown, redactor: Redactor): unknown {
  if (typeof value === "string") {
    return redactor.redact(value);
  }
  if (Array.isArray(value)) {
    return value.map((item) => redactJson(item, redactor));
  }
  if (typeof value === "object" && value !== null) {
    const out: Record<string, unknown> = {};
    for (const [key, item] of Object.entries(value)) {
      out[key] = redactJson(item, redactor);
    }
    return out;
  }
  return value;
}

export interface ToolCall {
  readonly name: string;
  readonly input: Record<string, unknown>;
  /** The call's result was an error (`is_error` on its `tool_result`), such as "Unknown skill". */
  readonly failed: boolean;
}

function record(value: unknown): Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : {};
}

function contentOf(event: Record<string, unknown>): Record<string, unknown>[] {
  const content = record(event.message).content;
  return Array.isArray(content) ? content.map(record) : [];
}

/** Every tool call the agent made, in order. */
export function toolCalls(events: readonly unknown[]): ToolCall[] {
  const failed = new Set<string>();
  for (const raw of events) {
    const event = record(raw);
    if (event.type !== "user") {
      continue;
    }
    for (const item of contentOf(event)) {
      if (
        item.type === "tool_result" &&
        item.is_error === true &&
        typeof item.tool_use_id === "string"
      ) {
        failed.add(item.tool_use_id);
      }
    }
  }
  const calls: ToolCall[] = [];
  for (const raw of events) {
    const event = record(raw);
    if (event.type !== "assistant") {
      continue;
    }
    for (const item of contentOf(event)) {
      if (item.type === "tool_use" && typeof item.name === "string") {
        calls.push({
          name: item.name,
          input: record(item.input),
          failed: typeof item.id === "string" && failed.has(item.id),
        });
      }
    }
  }
  return calls;
}

/** AC-8: how the agent loaded the skill, or null when it never did. A call that failed (an unknown skill, a missing
 * file) loaded nothing, so it does not count. */
export function skillUse(
  events: readonly unknown[],
  skill: string,
): string | null {
  const file = `.claude/skills/${skill}/SKILL.md`;
  for (const call of toolCalls(events)) {
    if (call.failed) {
      continue;
    }
    if (call.name === "Skill") {
      const named = [
        call.input.skill,
        call.input.command,
        call.input.name,
      ].find((v): v is string => typeof v === "string");
      const bare = named?.replace(/^\//, "");
      if (bare === skill || bare?.endsWith(`:${skill}`) === true) {
        return `Skill ${bare}`;
      }
    }
    if (
      call.name === "Read" &&
      typeof call.input.file_path === "string" &&
      call.input.file_path.endsWith(file)
    ) {
      return `Read ${file}`;
    }
    if (
      call.name === "Bash" &&
      typeof call.input.command === "string" &&
      call.input.command.includes(file)
    ) {
      return `Bash reading ${file}`;
    }
  }
  return null;
}

export interface ResultLine {
  readonly subtype: string;
  readonly isError: boolean;
  readonly turns: number;
  readonly costUsd: number | null;
  readonly text: string;
}

export function resultLine(events: readonly unknown[]): ResultLine | null {
  for (let i = events.length - 1; i >= 0; i--) {
    const event = record(events[i]);
    if (event.type === "result") {
      return {
        subtype: typeof event.subtype === "string" ? event.subtype : "unknown",
        isError: event.is_error === true,
        turns: typeof event.num_turns === "number" ? event.num_turns : 0,
        costUsd:
          typeof event.total_cost_usd === "number"
            ? event.total_cost_usd
            : null,
        text: typeof event.result === "string" ? event.result : "",
      };
    }
  }
  return null;
}

/**
 * Did the model say anything? An API refusal before the first turn has no assistant message of the model's own:
 * Claude Code's own notices (such as "Not logged in") come as assistant messages whose model is `<synthetic>`.
 */
export function hasAssistantTurn(events: readonly unknown[]): boolean {
  return events.some((e) => {
    const event = record(e);
    return (
      event.type === "assistant" &&
      record(event.message).model !== "<synthetic>"
    );
  });
}

export type Cap = "minutes" | "turns" | "usd";

export interface AgentOutcome {
  readonly events: readonly unknown[];
  readonly exitCode: number;
  readonly cap: Cap | null;
  readonly turns: number;
  /** The reported cost, or the cap when the run left no result line (AC-5). */
  readonly costUsd: number;
  readonly costKnown: boolean;
  /** The agent's API refused before any turn (AC-13). */
  readonly apiError: string | null;
  readonly durationS: number;
  readonly stderrTail: string;
}

/** Classifies a finished run from its events (pure, unit tested). */
export function classify(
  events: readonly unknown[],
  caps: Caps,
  timedOut: boolean,
): Pick<AgentOutcome, "cap" | "turns" | "costUsd" | "costKnown" | "apiError"> {
  const result = resultLine(events);
  let cap: Cap | null = timedOut ? "minutes" : null;
  if (cap === null && result !== null) {
    if (result.subtype === "error_max_turns") {
      cap = "turns";
    } else if (result.subtype === "error_max_budget_usd") {
      cap = "usd";
    }
  }
  const reported = timedOut ? null : (result?.costUsd ?? null);
  const costKnown = reported !== null;
  const costUsd = reported ?? caps.usd;
  let apiError: string | null = null;
  if (
    cap === null &&
    !hasAssistantTurn(events) &&
    (result === null || result.isError)
  ) {
    apiError =
      result === null
        ? "no result line"
        : `${result.subtype}: ${result.text.slice(0, 200)}`;
  }
  return { cap, turns: result?.turns ?? 0, costUsd, costKnown, apiError };
}

export interface AgentRunInput {
  readonly claude: string;
  readonly model: string;
  readonly caps: Caps;
  readonly cwd: string;
  readonly env: Readonly<Record<string, string>>;
  readonly prompt: string;
  readonly redactor: Redactor;
  /** Each redacted event, as it arrives. */
  readonly onEvent?: (event: unknown) => void;
}

export async function runAgent(input: AgentRunInput): Promise<AgentOutcome> {
  const events: unknown[] = [];
  const started = Date.now();
  const ran = await run(input.claude, agentArgs(input.model, input.caps), {
    cwd: input.cwd,
    env: input.env,
    input: input.prompt,
    timeoutMs: input.caps.minutes * 60_000,
    keep: 200_000,
    onLine: (line) => {
      if (line.trim() === "") {
        return;
      }
      let parsed: unknown;
      try {
        parsed = JSON.parse(line) as unknown;
      } catch {
        parsed = { type: "unparsed", text: line.slice(0, 2000) };
      }
      const clean = redactJson(parsed, input.redactor);
      events.push(clean);
      input.onEvent?.(clean);
    },
  });
  const outcome = classify(events, input.caps, ran.timedOut);
  return {
    ...outcome,
    events,
    exitCode: ran.code,
    durationS: Math.round((Date.now() - started) / 1000),
    stderrTail: input.redactor.redact(
      ran.out
        .split("\n")
        .filter((l) => !l.startsWith("{"))
        .slice(-40)
        .join("\n"),
    ),
  };
}
