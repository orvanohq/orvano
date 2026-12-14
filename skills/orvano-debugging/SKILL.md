---
name: orvano-debugging
description: Use when an Orvano call fails, an MCP tool or CLI command is refused, a list comes back empty, or a function misbehaves. Reads the problem's code, hint and request ID, explains the request from the logs, tries fixes as dry runs and retries safely.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Debug an Orvano app

Every Orvano failure is a problem+json answer with a stable `code`, a `detail` for this request, a `hint` that says what to do and a `request_id`. The project's log stream keeps what each request did, with the lines of any function it ran. Debug from those facts: never guess a cause from the HTTP status or the message text.

## When to use

- An SDK call throws, an HTTP call answers `4xx` or `5xx`, an MCP tool result is an error, or a CLI command exits with a code other than `0`.
- A list is empty, or a table, row or function "does not exist" though you made it.
- A change answered `pending_approval` and nothing happened yet.
- A function times out, crashes or answers the wrong thing (read `orvano-functions` too).

## The loop

1. Read the problem: `code`, `detail`, `hint` and `request_id`, and for `request.validation_failed` every entry of `errors` (`in`, `field`, `code`). The hint is written for you; do what it says first.
2. Explain the request: the MCP tool `explain_error` with `request_id`, or `orvano logs explain`. It answers a one sentence `summary`, the logged call, the error catalog's entry for its code and the lines of any function the call ran. A request reaches the logs a second or two after it ends, so on `logs.request_not_found` wait a few seconds and ask again.
3. Search wider when one request is not enough: `get_logs` or `orvano logs` with a level, service, function or text filter.
4. Try the fix as a dry run, then make it for real with an idempotency key.
5. Look the code up with `search_docs` or `get_doc api/errors` when the hint does not settle it.

```bash
orvano logs explain req_01jf8k2m4q0000000000000000
orvano logs --request-id req_01jf8k2m4q0000000000000000
orvano logs --level warn --since 15m
orvano logs --service functions --function send-welcome --since 2h
orvano logs --search "timed out" --since 1h
orvano logs --follow --service functions
```

`orvano logs` prints the newest entries (100, at most 200 with `--limit`) oldest first, with each request ID. `--follow` (or `-f`) polls every 2 seconds until Ctrl+C and takes no `--until`; with `--json` it writes one entry per line. A request entry holds the route pattern, operation, status, duration, `error_code` and who called, never the query, body or a header. Logs are kept 7 days by default. Reading them needs a member (viewer and up) or an agent token with the logs read scope; API keys are refused.

## SDK calls

Read a problem by hand when you call the API without an SDK. Match on `code`, never on `title` or `detail`:

<!-- sample: typescript/handle-problem.ts -->
```ts
// Calls an Orvano endpoint and, when it fails, reads the problem+json body.
// Run it with Node 26: node handle-problem.ts https://orvano.example.com/v1/nothing
interface FieldError {
  in: "body" | "query" | "path" | "header";
  field: string;
  code: string;
  detail: string;
}

interface Problem {
  type: string;
  title: string;
  status: number;
  code: string;
  detail: string;
  hint: string;
  docs_url: string;
  request_id: string;
  errors?: FieldError[];
}

export class OrvanoError extends Error {
  readonly problem: Problem;

  constructor(problem: Problem) {
    super(`${problem.code}: ${problem.detail}`);
    this.problem = problem;
  }
}

export async function call(url: string, init?: RequestInit): Promise<Response> {
  const response = await fetch(url, init);
  const type = response.headers.get("content-type") ?? "";
  if (!response.ok && type.startsWith("application/problem+json")) {
    throw new OrvanoError((await response.json()) as Problem);
  }
  return response;
}

const url = process.argv[2];
if (!url) {
  console.error(
    "Pass a URL, for example: node handle-problem.ts https://orvano.example.com/v1/nothing",
  );
  process.exit(1);
}

try {
  const response = await call(url);
  console.log(`${response.status} ${await response.text()}`);
} catch (error) {
  if (!(error instanceof OrvanoError)) throw error;
  const { problem } = error;
  // Match on code, never on title or detail: only the code is stable.
  console.error(`${problem.status} ${problem.code}`);
  console.error(`What went wrong: ${problem.detail}`);
  console.error(`What to do: ${problem.hint}`);
  for (const field of problem.errors ?? []) {
    console.error(
      `  ${field.in} ${field.field}: ${field.code} (${field.detail})`,
    );
  }
  console.error(`More: ${problem.docs_url}`);
  console.error(`Request: ${problem.request_id}`);
  process.exit(1);
}
```

In the TypeScript SDK every failure is an `OrvanoError`. An `OrvanoApiError` holds `status`, `code`, `title`, `detail`, `hint`, `docsUrl`, `requestId`, `errors`, `retryAfter` and `operation`; an `OrvanoNetworkError` means no answer came (`timedOut` says whether it timed out). An answer that is not a problem, often a proxy's error page, has the code `sdk.unexpected_response`. Branch with `isOrvanoError` and the code, as this sign in does for a rate limit:

<!-- sample: next/rate-limited-sign-in.ts -->
```ts
// app/sign-in/actions.ts: a sign in that names the user's real address to Orvano and tells the user when to try again.
"use server";

import { redirect } from "next/navigation";
import { isOrvanoError } from "orvano";
import { createServerClient } from "orvano/next";

export type SignInState = { error: string | null };

export async function signIn(
  _: SignInState,
  form: FormData,
): Promise<SignInState> {
  // ORVANO_FORWARDING_KEY alone is enough; the options are shown here to name them. The key holds only the
  // auth.forward_client_ip scope. Keep it in the server's environment: never give it a NEXT_PUBLIC_ name.
  const orvano = await createServerClient({
    forwardingKey: process.env.ORVANO_FORWARDING_KEY,
    // One proxy (Vercel, Netlify, Caddy, nginx) appends to X-Forwarded-For. Use 2 behind a CDN plus a proxy.
    trustedProxyHops: 1,
  });
  try {
    await orvano.auth.signInWithPassword({
      email: String(form.get("email") ?? ""),
      password: String(form.get("password") ?? ""),
    });
  } catch (error) {
    // Too many tries from this address, or for this email: Retry-After says when the window ends.
    if (isOrvanoError(error, "auth.rate_limited")) {
      const minutes = Math.ceil((error.retryAfter ?? 60) / 60);
      return {
        error: `Too many tries. Try again in ${minutes} minute${minutes === 1 ? "" : "s"}.`,
      };
    }
    if (isOrvanoError(error, "auth.invalid_credentials")) {
      return { error: "That email and password do not match." };
    }
    throw error;
  }
  redirect("/account");
}
```

- `isOrvanoError` checks the class and the code together, and your editor suggests every code.
- `error.retryAfter` holds the seconds from `Retry-After` on a `429`. Show it, or wait that long; never retry in a tight loop.
- The Dart SDK throws `OrvanoApiException` with the same fields, including `requestId` and `retryAfter`.

The SDKs already retry reads, dry runs and changes that carry an idempotency key, after a network failure, a timeout, `429`, `502`, `503`, `504` or `409` `idempotency.in_progress`, following `Retry-After`; past 10 seconds they throw at once. Add your own retries only around calls you make without an SDK, and keep one key for every attempt:

<!-- sample: typescript/safe-retry.ts -->
```ts
// Sends a changing request that is safe to retry: one Idempotency-Key for every attempt.
// Run it with Node 26: node safe-retry.ts https://orvano.example.com/v1/<path> '{"name":"Shop"}'
import { randomUUID } from "node:crypto";

const retryable = new Set([
  "idempotency.in_progress",
  "rate_limit.exceeded",
  "service.unavailable",
]);

export async function sendOnce(
  url: string,
  body: unknown,
  attempts = 5,
): Promise<Response> {
  // Make the key once, before the first attempt, and keep it for every retry.
  const key = randomUUID();

  for (let attempt = 1; ; attempt++) {
    let response: Response;
    try {
      response = await fetch(url, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "Idempotency-Key": key,
        },
        body: JSON.stringify(body),
      });
    } catch (networkError) {
      // The request may or may not have arrived. The same key makes a retry harmless either way.
      if (attempt >= attempts) throw networkError;
      await wait(attempt);
      continue;
    }

    if (response.ok) {
      if (response.headers.get("idempotency-replayed") === "true") {
        console.log("An earlier attempt made the change; this is its answer.");
      }
      return response;
    }

    const problem = (await response.clone().json()) as { code: string };
    if (!retryable.has(problem.code) || attempt >= attempts) {
      // idempotency.response_unavailable lands here: the change was made, so read the resource instead.
      return response;
    }

    await wait(attempt, response.headers.get("retry-after"));
  }
}

function wait(attempt: number, retryAfter?: string | null): Promise<void> {
  const seconds = retryAfter ? Number(retryAfter) : 2 ** (attempt - 1);
  return new Promise((resolve) => setTimeout(resolve, seconds * 1000));
}

const [url, json] = process.argv.slice(2);
if (!url || !json) {
  console.error("Pass a URL and a JSON body.");
  process.exit(1);
}

const response = await sendOnce(url, JSON.parse(json));
console.log(`${response.status} ${await response.text()}`);
```

- Make the `Idempotency-Key` once per change and send it with every attempt. A replay within 24 hours answers the saved result with `Idempotency-Replayed: true` and runs nothing.
- `idempotency.key_reused` (`422`) means the same key went with another request: use a new key for a new request. `idempotency.response_unavailable` (`409`) means the change was made; read the resource instead of sending it again.
- Retry only `idempotency.in_progress`, `rate_limit.exceeded` and `service.unavailable`, and the network failures. Everything else needs a fix first.

## Dry runs

Add `Orvano-Dry-Run: true` to a `POST`, `PATCH` or `DELETE` under `/v1`: Orvano runs the real request with the same rights and locks, then undoes it. A dry run that would succeed answers `200` with `dry_run`, the `status` and `result` the real call would answer and the `events` it would publish under `effects`; one that would fail answers the same error as the real call. Every MCP change tool takes `dry_run: true`, and the CLI takes `--dry-run`. IDs in a dry run's result are not kept, and any header value but `true` or `false` answers `dry_run.invalid`.

## Codes you will meet

Each code below is the `code` of a problem; read `get_doc api/errors` for the rest.

| Code                          | Status | What to do                                                                                     |
| ----------------------------- | ------ | ---------------------------------------------------------------------------------------------- |
| project.required              | 400    | Send the project ID in `Orvano-Project`; with the SDK, pass `project` to the client            |
| project.not_found             | 404    | The project ID is wrong; check `orvano.json` or `.orvano/link.json`                            |
| request.validation_failed     | 400    | Fix every entry in `errors`, then send again                                                   |
| auth.invalid_credentials      | 401    | Wrong email or password; show a message, do not retry                                          |
| auth.token_expired            | 401    | The SDK refreshes on its own; by hand, refresh the session, then retry                         |
| auth.role_required            | 403    | The member's role is too low; the detail names the role. Ask an admin                          |
| auth.scope_required           | 403    | The key or token lacks the scope in detail; scopes cannot be added, make a new key             |
| agent.approval_required       | 403    | A person must make this change, or an agent token with `admin` where that is enough            |
| db.table_not_found            | 404    | No such table, or no rule opens it to this caller. Check the name, then the table's rules      |
| db.column_not_found           | 400    | A column name is wrong; read the table's columns with `describe_schema`                        |
| db.row_not_found              | 404    | No such row, or the caller may not read it                                                     |
| db.permission_denied          | 403    | The rules let the caller read the row but not change it                                        |
| db.plan_stale                 | 409    | The schema changed since the plan: plan again, review, apply                                   |
| db.migration_failed           | 422    | A statement failed and nothing changed: fix the data named, apply the same plan again          |
| function.not_found            | 404    | No such function, or its `invoke` rule shuts this caller out                                   |
| rate_limit.exceeded           | 429    | Wait `Retry-After` seconds; limits are per caller per minute                                   |
| auth.rate_limited             | 429    | Sign in or email limits per address or email: wait `Retry-After`                               |
| service.unavailable           | 503    | Retry in a few seconds                                                                         |
| internal.error                | 500    | Retry once; if it repeats, give the `request_id` to whoever runs the server                    |

The default limits per minute are 120 for a caller with no sign in (per address), 600 per user or console account and 3000 per API key or agent token; every answer carries `RateLimit-Limit`, `RateLimit-Remaining` and `RateLimit-Reset`.

## Changes that wait for a person

Some changes an agent asks for never run on their own: a migration that drops data, rules changes from a token without `admin`, and every bucket or function delete. They answer `200` with `pending_approval` (`id`, `status`, `expires_at`), and nothing has changed yet. The CLI exits `10` with `cli.approval_pending`. Tell the person to approve the `apr_` ID in the console (**AI**, then **Approvals**), then poll `list_pending_approvals` (pass `status: "all"` to see outcomes) or `orvano approvals get`. Asking again with the same plan answers the same approval. An approval that comes back `voided` or `expired` ran nothing; plan again and ask again.

```bash
orvano approvals list --status all
orvano approvals get apr_01jf8k2m4q0000000000000001
```

## Common mistakes

- Branching on the message or the status instead of `code`. Only the code is stable.
- Reading an empty list as a bug in the query. A row a caller may not read is not there for them, and a table no rule opens looks missing (`db.table_not_found`). Fix the rules (`orvano-permissions`), never switch the app to a server key `ork_`.
- Retrying a change without an idempotency key, or with a new key per attempt, so it runs twice.
- Retrying at once on `429` or `rate_limit.exceeded` instead of waiting `Retry-After`.
- Calling `explain_error` the moment a call fails and giving up on `logs.request_not_found`. Wait a few seconds and ask again.
- Treating `pending_approval` as done, or asking for the same change again with a new plan. Wait for the person's decision.
- Pasting a token, key, password or secret into a log search, an issue or a chat to debug. Logs redact them; never type them into a search, which stays in the console's page address.
- Printing request bodies, user emails or secrets from a function to debug it. Every member can read those lines until they age out.

## Before you finish

- [ ] You found the failing call's `code` and `request_id`, and the fix follows its hint or its explanation.
- [ ] The fix was tried as a dry run first where it changes data or schema.
- [ ] Changes you send by hand carry one `Idempotency-Key` across retries, and retries wait `Retry-After`.
- [ ] No server key, agent token or secret was added to app code or logs to make the error go away, and every table and bucket the app uses has rules set.
- [ ] Anything waiting for approval was reported to the person with its `apr_` ID.
- [ ] Types were regenerated after any schema change, and the app builds and its tests pass.
