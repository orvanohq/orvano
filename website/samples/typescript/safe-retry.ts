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
