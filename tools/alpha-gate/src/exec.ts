// Runs a program and collects what it printed (the CLI, npm, npx, git, tar).

import { spawn } from "node:child_process";

import { StepFailure } from "./report.ts";

export interface Ran {
  readonly code: number;
  readonly stdout: string;
  readonly stderr: string;
}

export interface RunOptions {
  readonly cwd?: string;
  readonly env?: Record<string, string | undefined>;
  readonly input?: string;
  /** Echo the program's output while it runs (long steps such as Playwright). */
  readonly stream?: boolean;
  readonly timeoutMs?: number;
}

export function run(
  program: string,
  args: readonly string[],
  options: RunOptions = {},
): Promise<Ran> {
  return new Promise((resolve, reject) => {
    const child = spawn(program, args, {
      cwd: options.cwd,
      env: { ...process.env, ...options.env },
      stdio: ["pipe", "pipe", "pipe"],
      shell: process.platform === "win32",
      timeout: options.timeoutMs ?? 15 * 60_000,
    });
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (chunk: Buffer) => {
      stdout += chunk.toString();
      if (options.stream === true) {
        process.stdout.write(chunk);
      }
    });
    child.stderr.on("data", (chunk: Buffer) => {
      stderr += chunk.toString();
      if (options.stream === true) {
        process.stderr.write(chunk);
      }
    });
    child.on("error", reject);
    child.on("close", (code) => {
      resolve({ code: code ?? -1, stdout, stderr });
    });
    child.stdin.end(options.input ?? "");
  });
}

/** What npm and pub print when a registry does not list a version yet. */
const notListedYet =
  /\bETARGET\b|No matching version found|\bE404\b|doesn't match any versions|could not find package/;

/**
 * Like `runOk`, for an install that asks for a version published minutes ago: a registry's listing can lag, so a
 * refusal that says the version is unknown is tried again for `forMs`. Any other failure stops at once.
 */
export async function runOkWhenListed(
  program: string,
  args: readonly string[],
  options: RunOptions = {},
  forMs = 10 * 60_000,
  everyMs = 15_000,
): Promise<Ran> {
  const until = Date.now() + forMs;
  for (;;) {
    const ran = await run(program, args, options);
    if (
      ran.code === 0 ||
      !notListedYet.test(ran.stderr + ran.stdout) ||
      Date.now() + everyMs > until
    ) {
      if (ran.code !== 0) {
        throw new StepFailure(
          `${[program, ...args].join(" ")} exited ${ran.code}:\n${ran.stderr || ran.stdout}`,
        );
      }
      return ran;
    }
    await new Promise((done) => setTimeout(done, everyMs));
  }
}

/** Runs and fails the step unless the program exits 0. */
export async function runOk(
  program: string,
  args: readonly string[],
  options: RunOptions = {},
): Promise<Ran> {
  const ran = await run(program, args, options);
  if (ran.code !== 0) {
    throw new StepFailure(
      `${[program, ...args].join(" ")} exited ${ran.code}:\n${ran.stderr || ran.stdout}`,
    );
  }
  return ran;
}
