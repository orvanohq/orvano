// The instance admin's side of the gate (spec 0040, AC-5, AC-6, AC-10): plain HTTP calls with the console's session
// cookie, its CSRF token and the server's own Origin, exactly as the console and the smoke test make them.

import { StepFailure } from "./report.ts";

export interface Answer {
  readonly status: number;
  readonly body: unknown;
  readonly text: string;
  readonly headers: Headers;
}

/** A JSON object's field, or a failure naming the call. */
export function field(answer: Answer, name: string, call: string): string {
  const body = answer.body;
  if (typeof body === "object" && body !== null && name in body) {
    const value = (body as Record<string, unknown>)[name];
    if (typeof value === "string") {
      return value;
    }
  }
  throw new StepFailure(`${call} answered no "${name}": ${answer.text}`);
}

export class AdminApi {
  #cookie: string | undefined;
  #csrf: string | undefined;
  project: string | undefined;

  readonly url: string;

  constructor(url: string) {
    this.url = url;
  }

  get session(): { cookie: string; csrf: string } | undefined {
    return this.#cookie === undefined || this.#csrf === undefined
      ? undefined
      : { cookie: this.#cookie, csrf: this.#csrf };
  }

  useSession(cookie: string, csrf: string): void {
    this.#cookie = cookie;
    this.#csrf = csrf;
  }

  async send(
    method: string,
    path: string,
    body?: unknown,
    options: { project?: boolean; headers?: Record<string, string> } = {},
  ): Promise<Answer> {
    const headers: Record<string, string> = {
      Accept: "application/json",
      ...options.headers,
    };
    if (body !== undefined) {
      headers["Content-Type"] = "application/json";
    }
    if (method !== "GET") {
      headers.Origin = this.url;
    }
    if (this.#cookie !== undefined) {
      headers.Cookie = `__Host-orvano_session=${this.#cookie}`;
      if (method !== "GET" && this.#csrf !== undefined) {
        headers["Orvano-Csrf"] = this.#csrf;
      }
    }
    if (options.project === true) {
      if (this.project === undefined) {
        throw new StepFailure(
          `${method} ${path} needs a project, and none exists yet.`,
        );
      }
      headers["Orvano-Project"] = this.project;
    }
    const response = await fetch(`${this.url}${path}`, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      redirect: "manual",
      signal: AbortSignal.timeout(60_000),
    });
    const text = await response.text();
    let parsed: unknown;
    try {
      parsed = text === "" ? undefined : JSON.parse(text);
    } catch {
      parsed = undefined;
    }
    return {
      status: response.status,
      body: parsed,
      text,
      headers: response.headers,
    };
  }

  /** Sends and checks the status, failing the step with the call and its answer otherwise. */
  async expect(
    status: number,
    method: string,
    path: string,
    body?: unknown,
    options: { project?: boolean; headers?: Record<string, string> } = {},
  ): Promise<Answer> {
    const answer = await this.send(method, path, body, options);
    if (answer.status !== status) {
      throw new StepFailure(
        `${method} ${path} answered ${answer.status}, expected ${status}: ${answer.text}`,
      );
    }
    return answer;
  }

  /** Takes the session from a claim or sign in answer's Set-Cookie, then waits for the admin membership and CSRF. */
  async adoptSession(answer: Answer, call: string): Promise<void> {
    const cookies = answer.headers.getSetCookie();
    const found = cookies
      .map((c) => /^__Host-orvano_session=([^;]+)/.exec(c)?.[1])
      .find((v) => v !== undefined);
    if (found === undefined) {
      throw new StepFailure(`${call} set no __Host-orvano_session cookie.`);
    }
    this.#cookie = found;
    this.#csrf = undefined;
    // The admin membership arrives through the outbox (member.added), so the first reads may still say "none".
    const deadline = Date.now() + 30_000;
    for (;;) {
      const session = await this.expect(200, "GET", "/v1/account/session");
      const body = session.body as Record<string, unknown> | undefined;
      if (body?.access === "member" && body.role === "admin") {
        this.#csrf = field(session, "csrf_token", "GET /v1/account/session");
        return;
      }
      if (Date.now() > deadline) {
        throw new StepFailure(
          `The admin membership did not appear within 30 seconds: ${session.text}`,
        );
      }
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
  }
}
