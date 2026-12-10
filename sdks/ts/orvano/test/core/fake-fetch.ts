// A fake `fetch` for the core tests: it records each request and answers from a queue of handlers.

/** One request the fake saw. */
export type SeenRequest = {
  readonly url: string;
  readonly method: string;
  readonly headers: Record<string, string>;
  readonly body: unknown;
  readonly credentials: string | undefined;
  readonly signal: AbortSignal | undefined;
  /** A `multipart/form-data` body, as sent (spec 0041); only set when the body was one. */
  readonly form?: FormData;
  /** A `Blob` body, as sent (a tus chunk, spec 0045); only set when the body was one. */
  readonly rawBody?: Blob;
};

/** What a handler answers: a `Response`, an error to throw (no answer), or `"hang"` to wait for the abort. */
export type Answer = Response | Error | "hang";
export type Handler =
  Answer | ((request: SeenRequest) => Answer | Promise<Answer>);

export class FakeFetch {
  readonly requests: SeenRequest[] = [];
  readonly #handlers: Handler[];

  constructor(...handlers: Handler[]) {
    this.#handlers = handlers;
  }

  /** Adds answers for later requests. */
  push(...handlers: Handler[]): void {
    this.#handlers.push(...handlers);
  }

  readonly fetch = async (
    input: string | URL | Request,
    init?: RequestInit,
  ): Promise<Response> => {
    const headers: Record<string, string> = {};
    for (const [name, value] of Object.entries(
      (init?.headers ?? {}) as Record<string, string>,
    )) {
      headers[name.toLowerCase()] = value;
    }
    const request: SeenRequest = {
      url: input instanceof Request ? input.url : String(input),
      method: init?.method ?? "GET",
      headers,
      body:
        typeof init?.body === "string"
          ? (JSON.parse(init.body) as unknown)
          : undefined,
      credentials: init?.credentials,
      signal: init?.signal ?? undefined,
      ...(init?.body instanceof FormData ? { form: init.body } : {}),
      ...(init?.body instanceof Blob ? { rawBody: init.body } : {}),
    };
    this.requests.push(request);

    const handler = this.#handlers.shift();
    if (handler === undefined) {
      throw new Error(`No answer queued for ${request.method} ${request.url}.`);
    }
    const answer =
      typeof handler === "function" ? await handler(request) : handler;
    if (answer === "hang") {
      return new Promise<Response>((_, reject) => {
        request.signal?.addEventListener(
          "abort",
          () => reject(new DOMException("aborted", "AbortError")),
          {
            once: true,
          },
        );
      });
    }
    if (answer instanceof Error) {
      throw answer;
    }

    return answer;
  };

  /** The only request seen; fails when there was not exactly one. */
  get only(): SeenRequest {
    if (this.requests.length !== 1) {
      throw new Error(`Expected one request, saw ${this.requests.length}.`);
    }
    return this.requests[0]!;
  }
}

/** A JSON answer. */
export function json(
  status: number,
  body: unknown,
  headers: Record<string, string> = {},
): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json", ...headers },
  });
}

/** A problem+json answer. */
export function problem(
  status: number,
  code: string,
  extra: Record<string, unknown> = {},
  headers: Record<string, string> = {},
): Response {
  return new Response(
    JSON.stringify({
      type: "about:blank",
      title: "Problem",
      status,
      code,
      detail: `${code} happened.`,
      hint: "Try again.",
      ...extra,
    }),
    {
      status,
      headers: { "Content-Type": "application/problem+json", ...headers },
    },
  );
}

export const url = "https://orvano.test";
export const project = "prj_01hzy0000000000000000000aa";

let counter = 0;

/** A spec 0016 token body with a fresh access and refresh token. */
export function tokens(
  options: { expiresIn?: number; session?: string; user?: string } = {},
): Record<string, unknown> {
  counter++;
  const user = {
    id: options.user ?? "usr_1",
    email: "a@example.com",
    email_verified: false,
  };
  return {
    access_token: `access_${counter}`,
    token_type: "Bearer",
    expires_in: options.expiresIn ?? 900,
    access_token_expires_at: new Date(
      Date.now() + (options.expiresIn ?? 900) * 1000,
    ).toISOString(),
    refresh_token: `orr_${counter}`,
    session: { id: options.session ?? "uss_1", user_id: user.id },
    user,
  };
}

/** A store that keeps its values in a map the test can read. */
export class TestStore {
  readonly items = new Map<string, string>();
  failWrites = false;
  getItem(key: string): string | null {
    return this.items.get(key) ?? null;
  }
  setItem(key: string, value: string): void {
    if (this.failWrites) {
      throw new Error("Quota exceeded.");
    }
    this.items.set(key, value);
  }
  removeItem(key: string): void {
    this.items.delete(key);
  }
}
