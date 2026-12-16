// A fresh project per attempt (spec 0081, AC-3) and the approval loop (AC-7), all through the public /v1 API as the
// eval member: the admin who claimed the SDK test server, through its fifth CLI login `cli_token_eval`.

import { randomBytes, randomInt } from "node:crypto";
import { readFileSync } from "node:fs";
import { join } from "node:path";

import { Api, data, obj, str } from "./api.ts";
import type { Redactor } from "./redact.ts";
import type { Scenario } from "./scenario.ts";

export interface ServerFile {
  readonly url: string;
  readonly cliTokenEval: string;
  /** The sixth CLI login, signed in to the CLI of a scenario with `agent_login` (sites take a member's login). */
  readonly cliTokenSite: string | null;
  readonly mailpitUrl: string;
  /** Every string in the file that could be a credential, for the redactor. */
  readonly secrets: readonly string[];
}

export function readServerFile(path: string): ServerFile {
  const json = obj(JSON.parse(readFileSync(path, "utf8")) as unknown);
  const need = (name: string): string => {
    const value = json[name];
    if (typeof value !== "string" || value.length === 0) {
      throw new Error(
        `${path} has no "${name}"; start tools/Orvano.SdkTestServer from this checkout`,
      );
    }
    return value;
  };
  const secrets = Object.entries(json)
    .filter(
      ([name, value]) =>
        typeof value === "string" && /token|key|secret/.test(name),
    )
    .map(([, value]) => value as string);
  return {
    url: need("url"),
    cliTokenEval: need("cli_token_eval"),
    cliTokenSite:
      typeof json.cli_token_site === "string" && json.cli_token_site !== ""
        ? json.cli_token_site
        : null,
    mailpitUrl: need("mailpit_url"),
    secrets,
  };
}

export interface ContractScopes {
  readonly agent: readonly string[];
  readonly key: readonly string[];
}

/** The scope enums of the committed contract: what an agent token and a server key may hold. */
export function contractScopes(repoRoot: string): ContractScopes {
  const contract = obj(
    JSON.parse(
      readFileSync(join(repoRoot, "contract", "openapi.json"), "utf8"),
    ) as unknown,
  );
  const schemas = obj(obj(contract.components).schemas);
  const scopes = (schema: string): string[] => {
    const items = obj(obj(obj(obj(schemas[schema]).properties).scopes).items);
    const values = items.enum;
    if (!Array.isArray(values) || values.length === 0) {
      throw new Error(`contract/openapi.json has no scope enum on ${schema}`);
    }
    return values.filter((v): v is string => typeof v === "string");
  };
  return {
    agent: scopes("CreateAgentTokenRequest"),
    key: scopes("CreateApiKeyRequest"),
  };
}

export const forwardScope = "auth.forward_client_ip";
export const platformOrigin = "http://localhost:3000";

/** 6 lowercase base32 characters (a to z, 2 to 7): the attempt's eval ID. */
export function newEvalId(): string {
  const alphabet = "abcdefghijklmnopqrstuvwxyz234567";
  let id = "";
  for (let i = 0; i < 6; i++) {
    id += alphabet.charAt(randomInt(alphabet.length));
  }
  return id;
}

export function newPassword(): string {
  return `Ev1-${randomBytes(15).toString("base64url")}`;
}

export interface EvalUser {
  readonly name: string;
  readonly email: string;
  readonly password: string;
  readonly id: string;
  readonly accessToken: string;
}

export interface Provisioned {
  readonly project: string;
  readonly projectName: string;
  readonly evalId: string;
  readonly agentToken: string;
  readonly serverKey: string;
  readonly users: Readonly<Record<string, EvalUser>>;
  /** The eval member, in the attempt's project. */
  readonly manage: Api;
}

export async function migrate(
  manage: Api,
  description: string,
  operations: readonly unknown[],
): Promise<void> {
  const planned = await manage.post(
    "/v1/db/default/migrations",
    { description, operations },
    [201],
  );
  const id = str(planned, "id");
  const confirm = obj(planned.body).confirm;
  await manage.post(
    `/v1/db/default/migrations/${id}/apply`,
    Array.isArray(confirm) && confirm.length > 0 ? { confirm } : {},
    [200],
  );
}

export async function signUp(
  guest: Api,
  email: string,
  password: string,
): Promise<{ id: string; accessToken: string }> {
  const answer = await guest.post(
    "/v1/auth/password/sign_up",
    { email, password },
    [201],
  );
  const body = obj(answer.body);
  const id = obj(body.user).id;
  const accessToken = body.access_token;
  if (typeof id !== "string" || typeof accessToken !== "string") {
    throw new Error(`sign up of ${email} answered no user or access token`);
  }
  return { id, accessToken };
}

export async function signIn(
  guest: Api,
  email: string,
  password: string,
): Promise<string> {
  const answer = await guest.post(
    "/v1/auth/password/sign_in",
    { email, password },
    [200, 201],
  );
  return str(answer, "access_token");
}

export async function provision(
  server: ServerFile,
  scenario: Scenario,
  attempt: number,
  scopes: ContractScopes,
  redactor: Redactor,
): Promise<Provisioned> {
  const evalId = newEvalId();
  const projectName = `eval-${scenario.name}-${attempt}-${evalId}`;
  const member = new Api(server.url, server.cliTokenEval, null);
  const created = await member.post(
    "/v1/projects",
    { name: projectName },
    [201],
  );
  const project = str(created, "id");
  const manage = member.in(project);
  await manage.post(
    "/v1/platforms",
    { type: "web", name: "Skills eval", identifier: platformOrigin },
    [201],
  );

  const keyAnswer = await manage.post(
    "/v1/api_keys",
    {
      name: "Skills eval",
      scopes: scopes.key.filter((s) => s !== forwardScope),
    },
    [201],
  );
  const serverKey = str(keyAnswer, "secret");
  redactor.register(serverKey);

  const guest = new Api(server.url, null, project);
  const users: Record<string, EvalUser> = {};
  for (const name of scenario.setup.users) {
    const email = `${name}.${evalId}@example.com`;
    const password = newPassword();
    redactor.register(password);
    const { id, accessToken } = await signUp(guest, email, password);
    redactor.register(accessToken);
    users[name] = { name, email, password, id, accessToken };
  }

  for (const [i, step] of scenario.setup.steps.entries()) {
    if ("migrate" in step) {
      await migrate(manage, `eval_setup_${i}`, step.migrate);
    } else if ("rows" in step) {
      const as = step.rows.as;
      const user = users[as];
      const caller =
        as === "server"
          ? guest.as(serverKey)
          : guest.as(user?.accessToken ?? null);
      for (const row of step.rows.values) {
        await caller.post(
          `/v1/db/default/${encodeURIComponent(step.rows.table)}`,
          row,
          [201],
        );
      }
    } else {
      await manage.post("/v1/storage/buckets", step.bucket, [201]);
    }
  }

  const agentScopes = scopes.agent.filter(
    (s) => scenario.agentAdmin || s !== "admin",
  );
  const tokenAnswer = await manage.post(
    "/v1/agent_tokens",
    {
      name: `Skills eval ${scenario.name}`,
      scopes: agentScopes,
      expires_in_seconds: 7200,
      dry_run_only: false,
    },
    [201],
  );
  const agentToken = str(tokenAnswer, "token");
  redactor.register(agentToken);
  return { project, projectName, evalId, agentToken, serverKey, users, manage };
}

/** Best effort: the test server is thrown away anyway, so a failure is only reported. */
export async function deleteProject(
  manage: Api,
  project: string,
): Promise<string | null> {
  try {
    const answer = await manage.send("DELETE", `/v1/projects/${project}`);
    return answer.status === 204 || answer.status === 200
      ? null
      : `project delete answered ${answer.status}`;
  } catch (error) {
    return `project delete failed: ${(error as Error).message}`;
  }
}

export interface ApprovalRecord {
  readonly id: string;
  readonly kind: string;
  readonly status: string;
  readonly approved_at: string | null;
}

/** AC-7: approves every pending approval of the project, as the person who issued the agent's token would. */
export class ApprovalWatcher {
  readonly #manage: Api;
  readonly #intervalMs: number;
  readonly #seen = new Map<string, ApprovalRecord>();
  #timer: NodeJS.Timeout | undefined;
  #running: Promise<void> = Promise.resolve();
  #errors = 0;

  constructor(manage: Api, intervalMs = 5000) {
    this.#manage = manage;
    this.#intervalMs = intervalMs;
  }

  start(): void {
    this.#timer = setInterval(() => {
      this.#running = this.#running.then(() => this.poll());
    }, this.#intervalMs);
  }

  async poll(): Promise<void> {
    try {
      const pending = data(
        await this.#manage.get("/v1/approvals?status=pending&limit=100"),
      );
      for (const approval of pending) {
        const id = approval.id;
        if (
          typeof id !== "string" ||
          this.#seen.get(id)?.status === "approved"
        ) {
          continue;
        }
        const kind =
          typeof approval.kind === "string" ? approval.kind : "unknown";
        const answer = await this.#manage.send(
          "POST",
          `/v1/approvals/${id}/approve`,
          {},
        );
        const status =
          typeof obj(answer.body).status === "string"
            ? (obj(answer.body).status as string)
            : `answered ${answer.status}`;
        this.#seen.set(id, {
          id,
          kind,
          status,
          approved_at: status === "approved" ? new Date().toISOString() : null,
        });
      }
    } catch {
      this.#errors++;
    }
  }

  /** Stops the loop after one last look and answers every approval it saw. */
  async stop(): Promise<ApprovalRecord[]> {
    clearInterval(this.#timer);
    await this.#running;
    await this.poll();
    return [...this.#seen.values()];
  }

  get errors(): number {
    return this.#errors;
  }
}
