// Results (spec 0081, AC-13 to AC-15): results.json, summary.md, each attempt's files, all through the redactor, and the
// leak scan that deletes any file still holding a registered value.

import {
  mkdirSync,
  readdirSync,
  readFileSync,
  rmSync,
  statSync,
  writeFileSync,
} from "node:fs";
import { dirname, join, relative } from "node:path";

import type { ApprovalRecord } from "./provision.ts";
import type { Redactor } from "./redact.ts";
import type { Step } from "./checks.ts";

export type Status = "passed" | "failed" | "error" | "skipped";

export type Reason =
  | "check_failed"
  | "build_failed"
  | "skill_not_used"
  | "cap"
  | "setup_failed"
  | "agent_start_failed"
  | "api_error"
  | "run_budget"
  | "run_time"
  | "no_api_key"
  | "leak_scan";

export interface AttemptResult {
  readonly n: number;
  readonly status: Status;
  readonly reason: Reason | null;
  readonly cap: "minutes" | "turns" | "usd" | null;
  readonly turns: number;
  readonly cost_usd: number;
  readonly cost_known: boolean;
  readonly duration_s: number;
  readonly approvals: readonly ApprovalRecord[];
  readonly steps: readonly Step[];
  readonly note: string | null;
}

export interface ScenarioResult {
  readonly name: string;
  readonly skill: string | null;
  status: Status;
  readonly attempts: AttemptResult[];
}

export interface RunResult {
  readonly format: 1;
  readonly commit: string;
  readonly mode: "ci" | "local";
  readonly partial: boolean;
  readonly agent: {
    readonly name: "claude-code";
    readonly version: string;
    readonly model: string;
    readonly kind: "claude" | "none" | "golden";
  };
  readonly started_at: string;
  finished_at: string;
  cost_usd: number;
  readonly run_budget_usd: number;
  error: Reason | null;
  readonly scenarios: ScenarioResult[];
}

/** AC-13: passed if any attempt passed, else failed if any reached the agent and failed, else error. */
export function scenarioStatus(attempts: readonly AttemptResult[]): Status {
  if (attempts.some((a) => a.status === "passed")) {
    return "passed";
  }
  if (attempts.some((a) => a.status === "failed")) {
    return "failed";
  }
  if (attempts.length > 0 && attempts.every((a) => a.status === "skipped")) {
    return "skipped";
  }
  return "error";
}

/**
 * The no agent self test (AC-12): every scenario must fail on its bare seed for a reason of its own check or build.
 * `skill_used` always fails with no agent, so it proves nothing; a scenario that failed only there, or never reached
 * its check, has a check that would pass a seed that did nothing. Answers the names that do not hold.
 */
export function bareSeedProblems(
  scenarios: readonly ScenarioResult[],
): string[] {
  return scenarios
    .filter(
      (s) =>
        !s.attempts.some(
          (a) =>
            a.status === "failed" &&
            a.steps.some(
              (step) => step.status === "failed" && step.name !== "skill_used",
            ),
        ),
    )
    .map((s) => s.name);
}

export function firstFailure(attempt: AttemptResult): string {
  const step = attempt.steps.find((s) => s.status === "failed");
  if (step !== undefined) {
    return `${step.name}: ${step.detail}`;
  }
  return attempt.note ?? attempt.reason ?? "";
}

function cell(text: string): string {
  return text.replace(/\|/g, "\\|").replace(/\s+/g, " ").slice(0, 300);
}

export function summaryMarkdown(run: RunResult): string {
  const lines: string[] = [];
  const kind =
    run.agent.kind === "claude"
      ? `Claude Code ${run.agent.version}, ${run.agent.model}`
      : `self test, agent ${run.agent.kind}`;
  lines.push(
    `## Skills eval: ${run.scenarios.filter((s) => s.status === "passed").length} of ${run.scenarios.length} passed`,
  );
  lines.push("");
  lines.push(
    `Commit \`${run.commit.slice(0, 12)}\`, ${kind}, mode \`${run.mode}\`${run.partial ? ", partial (never counts for a release)" : ""}. Cost ${run.cost_usd.toFixed(2)} USD of a ${run.run_budget_usd.toFixed(2)} USD budget.${run.error === null ? "" : ` Run error: \`${run.error}\`.`}`,
  );
  lines.push("");
  lines.push(
    "| Scenario | Skill | Status | Attempts | Cost (USD) | First failed step |",
  );
  lines.push("|---|---|---|---|---|---|");
  for (const s of run.scenarios) {
    const last = s.attempts[s.attempts.length - 1];
    const cost = s.attempts.reduce((sum, a) => sum + a.cost_usd, 0);
    const failure =
      s.status === "passed" || last === undefined ? "" : firstFailure(last);
    lines.push(
      `| ${s.name} | ${s.skill ?? "none"} | ${s.status} | ${s.attempts.length} | ${cost.toFixed(2)} | ${cell(failure)} |`,
    );
  }
  for (const s of run.scenarios.filter((x) => x.status !== "passed")) {
    lines.push("");
    lines.push(`### ${s.name}: ${s.status}`);
    for (const a of s.attempts) {
      const where = a.cap === null ? "" : `, stopped by the ${a.cap} cap`;
      lines.push(
        `- Attempt ${a.n}: ${a.status}${a.reason === null ? "" : ` (${a.reason}${where})`}, ${a.turns} turns, ${a.cost_usd.toFixed(2)} USD, ${a.duration_s} s.`,
      );
      for (const step of a.steps) {
        lines.push(
          `  - ${step.status === "passed" ? "passed" : "**failed**"} \`${step.name}\`: ${cell(step.detail)}`,
        );
      }
      if (a.note !== null) {
        lines.push(`  - ${cell(a.note)}`);
      }
    }
  }
  if (
    run.scenarios.some((s) => s.attempts.some((a) => a.reason === "no_api_key"))
  ) {
    lines.push("");
    lines.push(noKeyNotice);
  }
  return `${lines.join("\n")}\n`;
}

export const noKeyNotice =
  "The skills eval was skipped: the secret ANTHROPIC_API_KEY is empty. A maintainer sets it in the GitHub environment `skills-eval` (Settings, Environments); see RELEASING.md. A skipped run never satisfies the release gate.";

function short(value: unknown, max: number): string {
  const text = typeof value === "string" ? value : JSON.stringify(value);
  return text.length > max
    ? `${text.slice(0, max)}… (${text.length - max} more characters)`
    : text;
}

function record(value: unknown): Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : {};
}

/** AC-15: each assistant message and tool call in order, tool results cut to 2,000 characters. */
export function transcriptMarkdown(events: readonly unknown[]): string {
  const out: string[] = ["# Transcript", ""];
  for (const raw of events) {
    const event = record(raw);
    const content = record(event.message).content;
    const items = Array.isArray(content) ? content.map(record) : [];
    if (event.type === "system" && event.subtype === "init") {
      const tools = Array.isArray(event.tools) ? event.tools.length : 0;
      const skills = Array.isArray(event.skills)
        ? (event.skills as unknown[]).join(", ")
        : "";
      out.push(
        `_Started: model ${short(event.model, 80)}, ${tools} tools${skills === "" ? "" : `, skills: ${skills}`}._`,
        "",
      );
    } else if (event.type === "assistant") {
      for (const item of items) {
        if (item.type === "text" && typeof item.text === "string") {
          out.push(`**Agent:** ${item.text.trim()}`, "");
        } else if (item.type === "tool_use") {
          out.push(
            `**Tool ${short(item.name, 80)}:** \`${short(item.input, 600).replace(/`/g, "'")}\``,
            "",
          );
        }
      }
    } else if (event.type === "user") {
      for (const item of items) {
        if (item.type === "tool_result") {
          const body = Array.isArray(item.content)
            ? item.content
                .map((c) =>
                  typeof record(c).text === "string"
                    ? (record(c).text as string)
                    : "",
                )
                .join("\n")
            : item.content;
          out.push(
            `<details><summary>Result${item.is_error === true ? " (error)" : ""}</summary>`,
            "",
            "```",
            short(body, 2000).replace(/```/g, "'''"),
            "```",
            "</details>",
            "",
          );
        }
      }
    } else if (event.type === "result") {
      out.push(
        `**Result:** ${short(event.subtype, 60)}, ${short(event.num_turns, 10)} turns, ${short(event.total_cost_usd, 20)} USD.`,
        "",
        short(event.result, 4000),
        "",
      );
    }
  }
  return `${out.join("\n")}\n`;
}

/** Writes a text file through the redactor. */
export function writeRedacted(
  path: string,
  text: string,
  redactor: Redactor,
): void {
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, redactor.redact(text));
}

function filesUnder(dir: string): string[] {
  const out: string[] = [];
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) {
      out.push(...filesUnder(path));
    } else {
      out.push(path);
    }
  }
  return out;
}

/** AC-15: deletes every file under `dir` that holds a registered value; answers their paths relative to `dir`. */
export function leakScan(
  dir: string,
  values: readonly string[],
  skip: (relativePath: string) => boolean = () => false,
): string[] {
  const hits: string[] = [];
  for (const file of filesUnder(dir)) {
    const rel = relative(dir, file);
    if (skip(rel)) {
      continue;
    }
    const text = readFileSync(file, "utf8");
    if (values.some((v) => v.length > 0 && text.includes(v))) {
      rmSync(file);
      hits.push(rel);
    }
  }
  return hits.sort();
}
