// Runs programs for the runner: each in its own process group, so a timeout or a stop kills the whole tree (the agent,
// a dev server and whatever they started), and with exactly the environment given, never the runner's own.

import { execFileSync, spawn, type ChildProcess } from "node:child_process";
import { existsSync, readdirSync, readlinkSync, realpathSync } from "node:fs";
import { connect } from "node:net";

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

/**
 * Kills a child's process group; safe to call twice or after it exited. The group is killed even when its leader has
 * already exited, because a dev server or watcher it started in the background may still hold the group (spec 0086,
 * AC-7b). This assumes the group's ID is not reused between the leader's exit and this call (milliseconds); the
 * sweep by working directory catches whatever left the group.
 */
export function killTree(child: ChildProcess): void {
  if (child.pid === undefined) {
    return;
  }
  try {
    process.kill(-child.pid, "SIGKILL");
  } catch {
    if (child.exitCode === null && child.signalCode === null) {
      try {
        child.kill("SIGKILL");
      } catch {
        // already gone
      }
    }
  }
}

/** The process IDs whose working directory is `root` or inside it (pure, unit tested). */
export function pidsInside(
  cwds: ReadonlyMap<number, string>,
  root: string,
  self: number,
): number[] {
  const prefix = root.endsWith("/") ? root : `${root}/`;
  return [...cwds]
    .filter(
      ([pid, cwd]) => pid !== self && (cwd === root || cwd.startsWith(prefix)),
    )
    .map(([pid]) => pid)
    .sort((a, b) => a - b);
}

/** Every process's working directory: /proc on Linux, `lsof -d cwd` elsewhere. Unreadable ones are left out. */
export function processCwds(): Map<number, string> {
  const cwds = new Map<number, string>();
  if (existsSync("/proc/self/cwd")) {
    for (const name of readdirSync("/proc")) {
      if (!/^\d+$/.test(name)) {
        continue;
      }
      try {
        cwds.set(Number(name), readlinkSync(`/proc/${name}/cwd`));
      } catch {
        // another user's process, or gone
      }
    }
    return cwds;
  }
  let out: string;
  try {
    out = execFileSync("lsof", ["-a", "-d", "cwd", "-F", "pn"], {
      encoding: "utf8",
      stdio: ["ignore", "pipe", "ignore"],
      maxBuffer: 64 * 1024 * 1024,
    });
  } catch (error) {
    // lsof exits 1 when some processes could not be read; its output is still good.
    const stdout = (error as { stdout?: unknown }).stdout;
    out = typeof stdout === "string" ? stdout : "";
  }
  let pid = -1;
  for (const line of out.split("\n")) {
    if (line.startsWith("p")) {
      pid = Number(line.slice(1));
    } else if (line.startsWith("n") && pid > 0) {
      cwds.set(pid, line.slice(1));
    }
  }
  return cwds;
}

/**
 * AC-7b: kills every process whose working directory is inside `root` (the attempt's folder), never any other, and
 * answers how many it killed.
 */
export function sweepProcesses(root: string): number {
  const real = (() => {
    try {
      return realpathSync(root);
    } catch {
      return root;
    }
  })();
  const cwds = processCwds();
  const pids = new Set([
    ...pidsInside(cwds, root, process.pid),
    ...pidsInside(cwds, real, process.pid),
  ]);
  for (const pid of pids) {
    try {
      process.kill(pid, "SIGKILL");
    } catch {
      // already gone
    }
  }
  return pids.size;
}

/** Waits until nothing accepts a connection on the port, up to `timeoutMs`; answers whether it is free. */
export async function waitPortFree(
  port: number,
  timeoutMs: number,
): Promise<boolean> {
  const until = Date.now() + timeoutMs;
  for (;;) {
    const busy = await new Promise<boolean>((resolve) => {
      const socket = connect({ host: "127.0.0.1", port });
      socket.setTimeout(1000);
      socket.once("connect", () => {
        socket.destroy();
        resolve(true);
      });
      socket.once("timeout", () => {
        socket.destroy();
        resolve(false);
      });
      socket.once("error", () => {
        resolve(false);
      });
    });
    if (!busy) {
      return true;
    }
    if (Date.now() >= until) {
      return false;
    }
    await new Promise((resolve) => setTimeout(resolve, 500));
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
