// The gate run's record (spec 0040, AC-4, AC-15): each step with its outcome and duration, written as report.md and
// report.json. Every secret the run handles is registered here and redacted from anything written.

import { writeFileSync } from "node:fs";
import { join } from "node:path";

export type StepStatus = "passed" | "failed" | "skipped";

export interface StepRecord {
  readonly name: string;
  readonly title: string;
  status: StepStatus;
  durationMs: number;
  notes: string[];
  failure?: string;
  /** Why a step that may be left out did not run (spec 0102, AC-15). The run can still pass. */
  leftOut?: string;
}

export interface RunFacts {
  readonly version: string;
  readonly url: string;
  readonly mode: "live" | "local";
  readonly startedAt: string;
  readonly node: string;
  readonly platform: string;
  readonly digests: string;
  readonly sdk: string;
  readonly cli: string;
  readonly flutter: string;
  readonly commit: string;
}

/** A failure inside a step: what was attempted, and what came back. */
export class StepFailure extends Error {}

/** Thrown by a step that may be left out, before it does anything: the machine lacks what it needs. */
export class StepLeftOut extends Error {}

const maxDetail = 4_000;

export class Report {
  readonly steps: StepRecord[] = [];
  readonly #secrets = new Set<string>();

  readonly facts: RunFacts;
  readonly outDir: string;

  constructor(facts: RunFacts, outDir: string) {
    this.facts = facts;
    this.outDir = outDir;
  }

  /** Registers a value that must never appear in the report. Short values are ignored, they would redact words. */
  secret(value: string | undefined): void {
    if (value !== undefined && value.length >= 8) {
      this.#secrets.add(value);
    }
  }

  redact(text: string): string {
    let out = text;
    for (const value of this.#secrets) {
      out = out.split(value).join("[redacted]");
    }
    // Tokens of every Orvano kind, even ones the run never registered (an answer that echoes a new one).
    out = out.replace(
      /\b(orl|ora|ork|ors)_[A-Za-z0-9_-]{16,}/g,
      "$1_[redacted]",
    );
    return out.replace(
      /__Host-orvano_session=[^;\s"]+/g,
      "__Host-orvano_session=[redacted]",
    );
  }

  /** Redacts and shortens a note or a failure to at most 4,000 characters. */
  clip(text: string): string {
    const out = this.redact(text);
    return out.length > maxDetail
      ? `${out.slice(0, maxDetail)}\n[... ${out.length - maxDetail} more characters]`
      : out;
  }

  /** Runs one step, timing it; a thrown error fails the step and is rethrown so the run stops. */
  async step(
    name: string,
    title: string,
    body: (note: (line: string) => void) => Promise<void>,
  ): Promise<void> {
    const record: StepRecord = {
      name,
      title,
      status: "passed",
      durationMs: 0,
      notes: [],
    };
    this.steps.push(record);
    process.stdout.write(`- ${title} ... `);
    const started = performance.now();
    try {
      await body((line) => record.notes.push(this.clip(line)));
      record.durationMs = Math.round(performance.now() - started);
      process.stdout.write(`passed (${seconds(record.durationMs)})\n`);
    } catch (error) {
      record.durationMs = Math.round(performance.now() - started);
      if (error instanceof StepLeftOut) {
        record.status = "skipped";
        record.leftOut = this.clip(error.message);
        record.notes.push(`Skipped: ${record.leftOut}`);
        process.stdout.write(`skipped: ${record.leftOut}\n`);
        return;
      }
      record.status = "failed";
      record.failure = this.clip(
        error instanceof Error ? error.message : String(error),
      );
      process.stdout.write(`FAILED (${seconds(record.durationMs)})\n`);
      throw error;
    }
  }

  /** Marks the steps that never ran, so the report lists the whole run. */
  skip(names: readonly (readonly [string, string])[]): void {
    for (const [name, title] of names) {
      if (!this.steps.some((s) => s.name === name)) {
        this.steps.push({
          name,
          title,
          status: "skipped",
          durationMs: 0,
          notes: [],
        });
      }
    }
  }

  get passed(): boolean {
    return this.steps.every(
      (s) => s.status === "passed" || s.leftOut !== undefined,
    );
  }

  write(extra: string): void {
    const json = {
      ...this.facts,
      passed: this.passed,
      steps: this.steps,
    };
    writeFileSync(
      join(this.outDir, "report.json"),
      this.redact(JSON.stringify(json, null, 2)) + "\n",
    );
    writeFileSync(join(this.outDir, "report.md"), renderMarkdown(this, extra));
  }
}

function seconds(ms: number): string {
  return `${(ms / 1000).toFixed(1)} s`;
}

export function renderMarkdown(report: Report, extra: string): string {
  const f = report.facts;
  const lines = [
    `# Private alpha gate run: ${f.version} (${f.mode})`,
    "",
    `**Result**: ${report.passed ? "passed" : "failed"}`,
    "",
    "| Fact | Value |",
    "|---|---|",
    `| Server | ${f.url} |`,
    `| Version | ${f.version} |`,
    `| Started (UTC) | ${f.startedAt} |`,
    `| Runner | Node ${f.node} on ${f.platform} |`,
    `| Checkout | ${f.commit} |`,
    `| CLI | ${f.cli} |`,
    `| orvano package | ${f.sdk} |`,
    `| orvano_flutter package | ${f.flutter} |`,
    "",
    "## Image digests",
    "",
    "```text",
    f.digests.trim() === ""
      ? "not given (pass --digests <file>)"
      : f.digests.trim(),
    "```",
    "",
    "## Steps",
    "",
    "| # | Step | Result | Time |",
    "|---|---|---|---|",
    ...report.steps.map(
      (s, i) =>
        `| ${i + 1} | ${s.title} | ${s.status} | ${s.status === "skipped" ? "" : seconds(s.durationMs)} |`,
    ),
    "",
  ];
  for (const s of report.steps) {
    if (s.notes.length === 0 && s.failure === undefined) {
      continue;
    }
    lines.push(`### ${s.title}`, "");
    for (const note of s.notes) {
      lines.push(`- ${note}`);
    }
    if (s.failure !== undefined) {
      lines.push("", "Failure:", "", "```text", s.failure, "```");
    }
    lines.push("");
  }
  if (extra.trim() !== "") {
    lines.push(extra.trim(), "");
  }
  return report.redact(lines.join("\n"));
}
