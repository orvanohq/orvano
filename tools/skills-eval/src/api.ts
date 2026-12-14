// A small /v1 client for the runner and the checks: one bearer credential (a CLI login, a server key or a user's
// access token), the project header, JSON in and out. Every change carries a fresh Idempotency-Key, as the CLI does.

import { randomUUID } from "node:crypto";

export interface Answer {
  readonly status: number;
  readonly body: unknown;
  readonly text: string;
}

export class ApiError extends Error {
  readonly answer: Answer;

  constructor(message: string, answer: Answer) {
    super(message);
    this.answer = answer;
  }
}

export class Api {
  readonly url: string;
  readonly #credential: string | null;
  readonly project: string | null;

  constructor(url: string, credential: string | null, project: string | null) {
    this.url = url.replace(/\/$/, "");
    this.#credential = credential;
    this.project = project;
  }

  /** The same caller in another project. */
  in(project: string): Api {
    return new Api(this.url, this.#credential, project);
  }

  /** Another credential on the same server and project (null for a guest). */
  as(credential: string | null): Api {
    return new Api(this.url, credential, this.project);
  }

  /** A GET whose answer is bytes (a file's content), with this client's credential (spec 0086). */
  async bytes(path: string): Promise<{ status: number; bytes: Buffer }> {
    const h: Record<string, string> = {};
    if (this.#credential !== null) {
      h.Authorization = `Bearer ${this.#credential}`;
    }
    if (this.project !== null) {
      h["Orvano-Project"] = this.project;
    }
    const response = await fetch(`${this.url}${path}`, {
      headers: h,
      signal: AbortSignal.timeout(60_000),
    });
    return {
      status: response.status,
      bytes: Buffer.from(await response.arrayBuffer()),
    };
  }

  async send(
    method: string,
    path: string,
    body?: unknown,
    headers: Record<string, string> = {},
  ): Promise<Answer> {
    const h: Record<string, string> = {
      Accept: "application/json",
      ...headers,
    };
    if (this.#credential !== null) {
      h.Authorization = `Bearer ${this.#credential}`;
    }
    if (this.project !== null) {
      h["Orvano-Project"] = this.project;
    }
    if (method !== "GET" && method !== "HEAD") {
      h["Idempotency-Key"] ??= randomUUID();
    }
    let payload: FormData | string | undefined;
    if (body instanceof FormData) {
      payload = body;
    } else if (body !== undefined) {
      h["Content-Type"] = "application/json";
      payload = JSON.stringify(body);
    }
    const response = await fetch(`${this.url}${path}`, {
      method,
      headers: h,
      body: payload,
      signal: AbortSignal.timeout(60_000),
    });
    const text = await response.text();
    let parsed: unknown = undefined;
    if (text.length > 0) {
      try {
        parsed = JSON.parse(text) as unknown;
      } catch {
        parsed = undefined;
      }
    }
    return { status: response.status, body: parsed, text };
  }

  /** Sends and fails unless the status is one of `ok`. */
  async expect(
    method: string,
    path: string,
    ok: readonly number[],
    body?: unknown,
  ): Promise<Answer> {
    const answer = await this.send(method, path, body);
    if (!ok.includes(answer.status)) {
      throw new ApiError(
        `${method} ${path} answered ${answer.status}: ${answer.text.slice(0, 1000)}`,
        answer,
      );
    }
    return answer;
  }

  get(path: string): Promise<Answer> {
    return this.expect("GET", path, [200]);
  }

  post(
    path: string,
    body?: unknown,
    ok: readonly number[] = [200, 201],
  ): Promise<Answer> {
    return this.expect("POST", path, ok, body ?? {});
  }
}

/** A field of a JSON object answer, as a string, or an error naming the call. */
export function str(answer: Answer, name: string): string {
  const value = obj(answer.body)[name];
  if (typeof value !== "string") {
    throw new ApiError(
      `the answer has no string "${name}": ${answer.text.slice(0, 500)}`,
      answer,
    );
  }
  return value;
}

/** A JSON object, or an empty one. */
export function obj(value: unknown): Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : {};
}

/** The `data` list of a page answer. */
export function data(answer: Answer): Record<string, unknown>[] {
  const list = obj(answer.body).data;
  return Array.isArray(list) ? list.map(obj) : [];
}

/** A value as a string when it is one, else empty. */
export function text(value: unknown): string {
  return typeof value === "string" ? value : "";
}

/** A member of a JSON object held in `body`, or undefined when the text is not a JSON object. */
export function jsonField(body: string, name: string): unknown {
  try {
    return obj(JSON.parse(body) as unknown)[name];
  } catch {
    return undefined;
  }
}
