// The agent build gate's rules (spec 0086): a gate scenario's verdict from its runs, the budget its runs not yet
// started reserve, the isolation tripwire over the agent's stream, and the record of the skills and MCP tools it used.
// Everything here is pure and unit tested; eval.ts wires it in.

import { posix } from "node:path";

import { skillUse, toolCalls } from "./agent.ts";
import type { Step } from "./checks.ts";
import type { AttemptResult, Status } from "./report.ts";
import type { Gate } from "./scenario.ts";

/** AC-7: the number of distinct runs with a passing attempt (an `api_error` retry reuses its run's `n`). */
export function gatePassed(attempts: readonly AttemptResult[]): number {
  return new Set(attempts.filter((a) => a.status === "passed").map((a) => a.n))
    .size;
}

/** AC-7: passed with enough passing runs, else failed when a run reached the agent, else skipped or error. */
export function gateStatus(
  attempts: readonly AttemptResult[],
  gate: Gate,
): Status {
  if (gatePassed(attempts) >= gate.passes) {
    return "passed";
  }
  if (attempts.some((a) => a.status === "passed" || a.status === "failed")) {
    return "failed";
  }
  if (attempts.length > 0 && attempts.every((a) => a.status === "skipped")) {
    return "skipped";
  }
  return "error";
}

/** The runs a gate scenario has started (each distinct `n`, whatever its end). */
export function runsStarted(attempts: readonly AttemptResult[]): number {
  return new Set(attempts.map((a) => a.n)).size;
}

export interface GateLoad {
  readonly runs: number;
  readonly started: number;
  readonly usd: number;
  readonly minutes: number;
}

/** AC-7a: what the gate runs not yet started still need, so a skill retry never takes their room. */
export function reservedForGates(loads: readonly GateLoad[]): {
  usd: number;
  minutes: number;
} {
  let usd = 0;
  let minutes = 0;
  for (const load of loads) {
    const left = Math.max(0, load.runs - load.started);
    usd += left * load.usd;
    minutes += left * load.minutes;
  }
  return { usd, minutes };
}

export interface HoldInput {
  /** A paid agent run: only it counts against the budget. */
  readonly paid: boolean;
  readonly spent: number;
  readonly capUsd: number;
  readonly capMinutes: number;
  readonly budget: number;
  /** When the attempt would start, and the run's deadline (both in ms). */
  readonly now: number;
  readonly deadline: number;
  /** What the gate runs not yet started still need (AC-7a); zero for a gate run itself. */
  readonly reserve: { readonly usd: number; readonly minutes: number };
}

/** Whether an attempt (or an `api_error` retry) may start: null, or the budget or time reason that holds it. */
export function holdReason(h: HoldInput): "run_budget" | "run_time" | null {
  if (h.paid && h.spent + h.capUsd + h.reserve.usd > h.budget) {
    return "run_budget";
  }
  if (h.now + (h.capMinutes + h.reserve.minutes) * 60_000 > h.deadline) {
    return "run_time";
  }
  return null;
}

function escape(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

/** A guarded root on a path boundary: the root, then `/`, a quote, a backslash (JSON), whitespace or the end. */
export function rootPattern(roots: readonly string[]): RegExp | null {
  const clean = [...new Set(roots.map((r) => r.replace(/\/+$/, "")))].filter(
    (r) => r.length > 1,
  );
  if (clean.length === 0) {
    return null;
  }
  return new RegExp(
    `(?:${clean.map(escape).join("|")})(?=[/"'\\\\\\s\`]|$)`,
    "m",
  );
}

/**
 * A web client in command position and the literal host it is pointed at (AC-8). Command position is the start, a
 * separator, a substitution or a backtick, followed by any of the common wrappers (`sudo`, `env`, `timeout 5`,
 * `then`, `bash -c "`, `X=1`). The host is read after any userinfo, so `https://localhost@evil.test` gives `evil.test`.
 */
const webClient =
  /(?:^|[;&|(\n`{]|\$\()\s*(?:(?:sudo|env|nohup|time|exec|command|then|do|else|xargs)\s+(?:-\S+\s+)*|timeout\s+(?:-\S+\s+)*\S+\s+|[A-Za-z_][A-Za-z0-9_]*=\S*\s+|(?:ba|z|da)?sh\s+-c\s+["']?)*(?:curl|wget|xh|lynx|w3m|https?|git\s+(?:clone|fetch|pull|ls-remote))\b[^\n;&|]*?\bhttps?:\/\/(?:[^\s/@'"]*@)?(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9.-]+)/g;

/** The hosts a web client may reach, from the server's URL. */
export function allowedHost(host: string, serverHost: string): boolean {
  const h = host.toLowerCase();
  return (
    h === serverHost.toLowerCase() ||
    h === "localhost" ||
    h === "127.0.0.1" ||
    h === "::1" ||
    h.endsWith(".localhost")
  );
}

/** The host of a capture: a bracketed IPv6 address loses its brackets. */
function hostOf(capture: string): string {
  return capture.startsWith("[") ? capture.slice(1, -1) : capture;
}

/** AC-8: the first web client in a shell command aimed at a host outside the allow list, or null. */
export function webBreach(command: string, serverHost: string): string | null {
  for (const match of command.matchAll(webClient)) {
    const host = hostOf(match[1] ?? "");
    if (host !== "" && !allowedHost(host, serverHost)) {
      return host;
    }
  }
  return null;
}

export interface IsolationInput {
  /** The guarded roots: the checkout, the main checkout and the output folder, each as given and as its real path. */
  readonly roots: readonly string[];
  readonly serverHost: string;
  /** The folders of skills/. */
  readonly skills: readonly string[];
  /** The attempt's work folder, as given and as its real path, for the local SKILL.md rule. */
  readonly works: readonly string[];
  /** The agent's HOME: `~` and `$HOME` in the stream are read as this folder. */
  readonly home: string;
  /** Local sign in mode: the real HOME may hold personal skills. */
  readonly localSignIn: boolean;
}

function record(value: unknown): Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : {};
}

function contentItems(
  event: Record<string, unknown>,
): Record<string, unknown>[] {
  const content = record(event.message).content;
  return Array.isArray(content) ? content.map(record) : [];
}

function cut(text: string): string {
  const flat = text.replace(/\s+/g, " ").trim();
  return flat.length > 200 ? `${flat.slice(0, 197)}...` : flat;
}

const scenariosPath = "/tools/skills-eval/scenarios/";

/** AC-8: answers the first breach as a one line detail, or null when the stream stayed inside its bounds. */
export function isolationBreach(
  events: readonly unknown[],
  input: IsolationInput,
): string | null {
  const guarded = rootPattern(input.roots);
  const names = (text: string): boolean => {
    const plain = expandHome(text, input.home);
    return (guarded?.test(plain) ?? false) || plain.includes(scenariosPath);
  };
  const skillsDirs = input.works.map(
    (w) => `${w.replace(/\/+$/, "")}/.claude/skills/`,
  );
  const failed = new Set(failedIds(events));

  for (const raw of events) {
    const event = record(raw);
    for (const item of contentItems(event)) {
      if (event.type === "assistant" && item.type === "tool_use") {
        const name = typeof item.name === "string" ? item.name : "";
        const tool = record(item.input);
        const text = JSON.stringify(tool);
        if (name === "WebFetch" || name === "WebSearch") {
          return `${name} call: ${cut(text)}`;
        }
        if (names(text)) {
          return `${name} names a guarded folder: ${cut(text)}`;
        }
        if (name === "Bash" && typeof tool.command === "string") {
          const host = webBreach(tool.command, input.serverHost);
          if (host !== null) {
            return `Bash reaches ${host}: ${cut(tool.command)}`;
          }
        }
        if (input.localSignIn) {
          const ok = !(typeof item.id === "string" && failed.has(item.id));
          if (name === "Skill" && ok) {
            const named = [tool.skill, tool.command, tool.name].find(
              (v): v is string => typeof v === "string",
            );
            const bare = (named ?? "").replace(/^\//, "");
            const skill = bare.includes(":")
              ? (bare.split(":").pop() ?? "")
              : bare;
            if (!input.skills.includes(skill)) {
              return `Skill ${bare} is not an Orvano skill`;
            }
          }
          if (
            name === "Read" &&
            ok &&
            typeof tool.file_path === "string" &&
            tool.file_path.endsWith("SKILL.md") &&
            !insideSkills(tool.file_path, skillsDirs, input.home)
          ) {
            return `Read of a skill outside the project: ${cut(tool.file_path)}`;
          }
        }
      }
      if (event.type === "user" && item.type === "tool_result") {
        const text = JSON.stringify(item.content ?? "");
        if (names(text)) {
          return `a tool result names a guarded folder: ${cut(text)}`;
        }
      }
    }
  }
  return null;
}

/** `~/`, `$HOME/` and `${HOME}/` read as the HOME folder, so a guarded root under HOME is found in either form. */
export function expandHome(text: string, home: string): string {
  const h = home.replace(/\/+$/, "");
  return h === ""
    ? text
    : text.replace(
        /(^|[\s"'=:(`])(?:~|\$HOME|\$\{HOME\})(?=\/|["'\s`]|$)/gm,
        `$1${h}`,
      );
}

/** A SKILL.md path inside the project's installed skills, after `~` and `..` are resolved. */
function insideSkills(
  file: string,
  skillsDirs: readonly string[],
  home: string,
): boolean {
  const expanded = expandHome(file, home);
  const path = posix.normalize(
    expanded.startsWith("/") ? expanded : `/__work__/${expanded}`,
  );
  if (path.startsWith("/__work__/.claude/skills/")) {
    return true;
  }
  return skillsDirs.some((dir) => path.startsWith(dir));
}

function failedIds(events: readonly unknown[]): string[] {
  const ids: string[] = [];
  for (const raw of events) {
    const event = record(raw);
    if (event.type !== "user") {
      continue;
    }
    for (const item of contentItems(event)) {
      if (
        item.type === "tool_result" &&
        item.is_error === true &&
        typeof item.tool_use_id === "string"
      ) {
        ids.push(item.tool_use_id);
      }
    }
  }
  return ids;
}

export interface InputsUsed {
  readonly skillsUsed: string[];
  readonly mcpTools: Record<string, number>;
  /** At least one MCP call answered without an error. */
  readonly mcpOk: boolean;
}

/** AC-9: the Orvano skills the agent loaded and the MCP tools it called. */
export function inputsUsed(
  events: readonly unknown[],
  skills: readonly string[],
): InputsUsed {
  const skillsUsed = skills.filter((s) => skillUse(events, s) !== null).sort();
  const mcpTools: Record<string, number> = {};
  let mcpOk = false;
  for (const call of toolCalls(events)) {
    if (!call.name.startsWith("mcp__orvano__")) {
      continue;
    }
    mcpTools[call.name] = (mcpTools[call.name] ?? 0) + 1;
    if (!call.failed) {
      mcpOk = true;
    }
  }
  return { skillsUsed, mcpTools, mcpOk };
}

/** AC-9 and AC-11: the `inputs_used` step, which needs a skill load and an MCP call that answered without an error. */
export function inputsStep(used: InputsUsed | null, noSkills: boolean): Step {
  const tools = Object.values(used?.mcpTools ?? {}).reduce((a, b) => a + b, 0);
  const skills = used?.skillsUsed ?? [];
  const skillsPart =
    skills.length > 0 ? `skills ${skills.join(", ")}` : "no skill loaded";
  const mcpPart =
    used?.mcpOk === true
      ? `${tools} MCP tool calls`
      : "no MCP tool call answered without an error";
  if (noSkills) {
    return {
      name: "inputs_used",
      status: "skipped",
      detail: `baseline: no skills installed; ${mcpPart}`,
    };
  }
  return {
    name: "inputs_used",
    status: skills.length > 0 && used?.mcpOk === true ? "passed" : "failed",
    detail: `${skillsPart}; ${mcpPart}`,
  };
}

/** AC-8: a PATH without any entry under a guarded root. */
export function guardPath(path: string, roots: readonly string[]): string {
  const pattern = rootPattern(roots);
  return path
    .split(":")
    .filter((entry) => entry !== "" && !(pattern?.test(entry) ?? false))
    .join(":");
}

/** AC-8: the names of environment variables whose value still names a guarded root. */
export function guardedEnvNames(
  env: Readonly<Record<string, string>>,
  roots: readonly string[],
): string[] {
  const pattern = rootPattern(roots);
  if (pattern === null) {
    return [];
  }
  return Object.entries(env)
    .filter(([, value]) => pattern.test(value))
    .map(([name]) => name)
    .sort();
}
