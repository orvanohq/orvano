// What a scenario's check.ts gets (spec 0081, AC-10, AC-11): the attempt's project and folder, clients, named steps,
// the built app on port 3000, a headless page and a shell. The first failed step ends the check.

import type { ChildProcess } from "node:child_process";
import { globSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";

import type { Browser, Page } from "playwright";

import { Api } from "./api.ts";
import { killTree, sh, startShell, tail } from "./exec.ts";
import { signIn, type EvalUser } from "./provision.ts";
import type { Redactor } from "./redact.ts";

export interface Step {
  readonly name: string;
  /** `skipped` only for a step a `--no-skills` baseline does not hold to (spec 0086, AC-11). */
  readonly status: "passed" | "failed" | "skipped";
  readonly detail: string;
}

export class CheckFailed extends Error {}

export interface CheckUser {
  readonly email: string;
  readonly password: string;
  readonly id: string;
  /** A client of the project signed in as this user (a fresh sign in). */
  as(): Promise<Api>;
}

export interface CheckContext {
  readonly dir: string;
  readonly project: string;
  readonly url: string;
  readonly evalId: string;
  readonly manage: Api;
  readonly server: Api;
  readonly client: Api;
  readonly users: Readonly<Record<string, CheckUser>>;
  readonly mailpit: string;
  expect(step: string, ok: boolean, detail: string): void;
  log(text: string): void;
  /** Registers a value the check made (a password) for redaction and the leak scan (spec 0086). */
  secret(value: string): void;
  startApp(): Promise<{ baseUrl: string }>;
  page(): Promise<Page>;
  run(
    cmd: string,
    opts?: { timeoutMs?: number; cwd?: string; env?: Record<string, string> },
  ): Promise<{ code: number; out: string }>;
  /** Polls `probe` until it answers true or the time is up; answers the last result. */
  waitFor(
    probe: () => Promise<boolean>,
    timeoutMs: number,
    everyMs?: number,
  ): Promise<boolean>;
}

export type CheckFunction = (t: CheckContext) => Promise<void>;

/** A setup user by name; a scenario that names a user it did not set up is a bug in that scenario. */
export function userOf(t: CheckContext, name: string): CheckUser {
  const user = t.users[name];
  if (user === undefined) {
    throw new Error(`the scenario's setup has no user ${name}`);
  }
  return user;
}

export const appPort = 3000;

export interface CheckSetup {
  readonly dir: string;
  readonly project: string;
  readonly url: string;
  readonly evalId: string;
  readonly manage: Api;
  readonly serverKey: string;
  readonly users: Readonly<Record<string, EvalUser>>;
  readonly mailpit: string;
  readonly start: string | null;
  /** The agent's environment without the model key. */
  readonly env: Readonly<Record<string, string>>;
  /** The run's redactor, so `secret` registers with it. */
  readonly redactor: Redactor;
}

export interface CheckRun {
  readonly context: CheckContext;
  readonly steps: Step[];
  readonly logText: () => string;
  close(): Promise<void>;
}

async function portAnswers(port: number): Promise<boolean> {
  try {
    await fetch(`http://localhost:${port}/`, {
      signal: AbortSignal.timeout(3000),
      redirect: "manual",
    });
    return true;
  } catch {
    return false;
  }
}

export async function waitFor(
  probe: () => Promise<boolean>,
  timeoutMs: number,
  everyMs = 500,
): Promise<boolean> {
  const until = Date.now() + timeoutMs;
  for (;;) {
    if (await probe()) {
      return true;
    }
    if (Date.now() >= until) {
      return false;
    }
    await new Promise((resolve) => setTimeout(resolve, everyMs));
  }
}

export function makeCheck(setup: CheckSetup): CheckRun {
  const steps: Step[] = [];
  let log = "";
  let app: ChildProcess | null = null;
  let appOutput = "";
  let browser: Browser | null = null;
  const guest = new Api(setup.url, null, setup.project);

  const users: Record<string, CheckUser> = {};
  for (const [name, user] of Object.entries(setup.users)) {
    users[name] = {
      email: user.email,
      password: user.password,
      id: user.id,
      as: async () => guest.as(await signIn(guest, user.email, user.password)),
    };
  }

  const context: CheckContext = {
    dir: setup.dir,
    project: setup.project,
    url: setup.url,
    evalId: setup.evalId,
    manage: setup.manage,
    server: guest.as(setup.serverKey),
    client: guest,
    users,
    mailpit: setup.mailpit,
    expect(step, ok, detail) {
      steps.push({ name: step, status: ok ? "passed" : "failed", detail });
      log += `${ok ? "passed" : "FAILED"} ${step}: ${detail}\n`;
      if (!ok) {
        throw new CheckFailed(`${step}: ${detail}`);
      }
    },
    log(text) {
      log += `${text}\n`;
    },
    secret(value) {
      setup.redactor.register(value);
    },
    async startApp() {
      if (setup.start === null) {
        throw new Error("the scenario has no start command");
      }
      if (app !== null) {
        return { baseUrl: `http://localhost:${appPort}` };
      }
      if (await portAnswers(appPort)) {
        context.expect(
          "start_app",
          false,
          `port ${appPort} is already in use before the app started`,
        );
      }
      app = startShell(
        setup.start,
        setup.dir,
        { ...setup.env, PORT: String(appPort) },
        (text) => {
          appOutput = (appOutput + text).slice(-20_000);
        },
      );
      const exited = (): boolean =>
        app?.exitCode !== null || app.signalCode !== null;
      const up = await waitFor(
        async () => exited() || (await portAnswers(appPort)),
        120_000,
        1000,
      );
      if (!up || exited()) {
        context.expect(
          "start_app",
          false,
          `\`${setup.start}\` did not answer on port ${appPort}:\n${tail(appOutput, 30)}`,
        );
      }
      context.expect(
        "start_app",
        true,
        `\`${setup.start}\` answers on port ${appPort}`,
      );
      return { baseUrl: `http://localhost:${appPort}` };
    },
    async page() {
      if (browser === null) {
        const { chromium } = await import("playwright");
        browser = await chromium.launch({ headless: true });
      }
      const page = await browser.newPage();
      page.setDefaultTimeout(15_000);
      return page;
    },
    async run(cmd, opts = {}) {
      const ran = await sh(cmd, {
        cwd: opts.cwd ?? setup.dir,
        env: { ...setup.env, ...opts.env },
        timeoutMs: opts.timeoutMs ?? 5 * 60_000,
      });
      log += `$ ${cmd} (exit ${ran.code}${ran.timedOut ? ", timed out" : ""})\n${tail(ran.out, 60)}\n`;
      return { code: ran.code, out: ran.out };
    },
    waitFor,
  };

  return {
    context,
    steps,
    logText: () =>
      appOutput === ""
        ? log
        : `${log}\n--- app output (tail) ---\n${tail(appOutput, 60)}\n`,
    async close() {
      if (browser !== null) {
        await browser.close().catch(() => undefined);
      }
      if (app !== null) {
        killTree(app);
      }
    },
  };
}

const secretShape = /\b(ork|ora)_[0-9A-Za-z]{20,}/;
const neverScanned = [
  "**/node_modules/**",
  "**/.dart_tool/**",
  "**/.env*",
  "**/.git/**",
];

/** AC-11: files under `client_paths` holding a server key or an agent token. */
export function secretsInClient(
  dir: string,
  globs: readonly string[],
): string[] {
  const hits: string[] = [];
  const files = globSync([...globs], { cwd: dir, exclude: neverScanned });
  for (const file of new Set(files)) {
    const path = join(dir, file);
    try {
      if (!statSync(path).isFile() || statSync(path).size > 20_000_000) {
        continue;
      }
      const match = secretShape.exec(readFileSync(path, "latin1"));
      if (match !== null) {
        hits.push(
          `${file} holds a ${match[1] === "ork" ? "server key" : "agent token"}`,
        );
      }
    } catch {
      // a file that vanished or cannot be read holds nothing to ship
    }
  }
  return hits.sort();
}
