// Runs programs for the runner: each in its own process group, so a timeout or a stop kills the whole tree (the agent,
// a dev server and whatever they started), and with exactly the environment given, never the runner's own.

import { spawn, type ChildProcess } from "node:child_process";

export interface Ran {
  readonly code: number;
  /** stdout and stderr interleaved as they arrived. */
  readonly out: string;
  readonly timedOut: boolean;
}

export interface RunOptions {
  readonly cwd: string;
  /** The whole environment of the child: nothing from process.env is added. */
  readonly env: Readonly<Record<string, string>>;
  readonly input?: string;
  readonly timeoutMs: number;
  /** Called with each complete stdout line (the agent's stream). */
  readonly onLine?: (line: string) => void;
  /** Keep at most this many characters of output (the tail). */
  readonly keep?: number;
}

/** Kills a child's process group; safe to call twice or after it exited. */
export function killTree(child: ChildProcess): void {
  if (
    child.pid === undefined ||
    child.exitCode !== null ||
    child.signalCode !== null
  ) {
    return;
  }
  try {
    process.kill(-child.pid, "SIGKILL");
  } catch {
    try {
      child.kill("SIGKILL");
    } catch {
      // already gone
    }
  }
}

export function run(
  program: string,
  args: readonly string[],
  options: RunOptions,
): Promise<Ran> {
  return new Promise((resolve, reject) => {
    const child = spawn(program, args, {
      cwd: options.cwd,
      env: { ...options.env },
      stdio: ["pipe", "pipe", "pipe"],
      detached: true,
    });
    const keep = options.keep ?? 2_000_000;
    let out = "";
    let pending = "";
    let timedOut = false;
    const append = (text: string): void => {
      out += text;
      if (out.length > keep * 2) {
        out = out.slice(-keep);
      }
    };
    child.stdout.on("data", (chunk: Buffer) => {
      const text = chunk.toString();
      append(text);
      if (options.onLine !== undefined) {
        pending += text;
        let at = pending.indexOf("\n");
        while (at >= 0) {
          options.onLine(pending.slice(0, at));
          pending = pending.slice(at + 1);
          at = pending.indexOf("\n");
        }
      }
    });
    child.stderr.on("data", (chunk: Buffer) => {
      append(chunk.toString());
    });
    const timer = setTimeout(() => {
      timedOut = true;
      killTree(child);
    }, options.timeoutMs);
    child.on("error", (error) => {
      clearTimeout(timer);
      reject(error);
    });
    child.on("close", (code) => {
      clearTimeout(timer);
      if (options.onLine !== undefined && pending.length > 0) {
        options.onLine(pending);
      }
      // A dev server or watcher the command left behind goes with it.
      killTree(child);
      resolve({
        code: code ?? -1,
        out: out.length > keep ? out.slice(-keep) : out,
        timedOut,
      });
    });
    child.stdin.on("error", () => {
      // a child that never reads its input closes the pipe early
    });
    child.stdin.end(options.input ?? "");
  });
}

/** A shell command line, as `build` and `start` hold them. */
export function sh(command: string, options: RunOptions): Promise<Ran> {
  return run("/bin/sh", ["-c", command], options);
}

/** Starts a long running shell command (an app server); the caller stops it with killTree. */
export function startShell(
  command: string,
  cwd: string,
  env: Readonly<Record<string, string>>,
  onOutput: (text: string) => void,
): ChildProcess {
  const child = spawn("/bin/sh", ["-c", command], {
    cwd,
    env: { ...env },
    stdio: ["ignore", "pipe", "pipe"],
    detached: true,
  });
  child.stdout.on("data", (chunk: Buffer) => {
    onOutput(chunk.toString());
  });
  child.stderr.on("data", (chunk: Buffer) => {
    onOutput(chunk.toString());
  });
  return child;
}

/** The last `lines` lines of a text. */
export function tail(text: string, lines: number): string {
  const all = text.trimEnd().split("\n");
  return all.slice(-lines).join("\n");
}
