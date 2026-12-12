// Sends a test event to a webhook, waits until it ends, then sends again every failed message of the last hour.
// It runs on your own machine or server with an agent token that holds webhooks.read and webhooks.write:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... ORVANO_PROJECT=prj_... WEBHOOK_ID=whk_... node replay-webhook.ts
type WebhookMessage = {
  id: string;
  webhook_id: string;
  event_type: string;
  test: boolean;
  status: "pending" | "retrying" | "succeeded" | "failed" | "canceled";
  attempt_count: number;
  response_status: number | null;
  error: string | null;
  created_at: string;
};

type Page<T> = { data: T[]; next_cursor: string | null };

const base = process.env.ORVANO_URL ?? "http://localhost:8080";
const token = process.env.ORVANO_TOKEN ?? "";
const project = process.env.ORVANO_PROJECT ?? "";
const webhook = process.env.WEBHOOK_ID ?? "";

async function call<T>(
  method: "GET" | "POST",
  path: string,
  body?: unknown,
): Promise<T> {
  const response = await fetch(new URL(path, base), {
    method,
    headers: {
      Accept: "application/json",
      Authorization: `Bearer ${token}`,
      "Orvano-Project": project,
      // A retried POST with the same key is answered once, so a replay never runs twice.
      ...(method === "POST"
        ? {
            "Content-Type": "application/json",
            "Idempotency-Key": crypto.randomUUID(),
          }
        : {}),
    },
    ...(method === "POST" ? { body: JSON.stringify(body ?? {}) } : {}),
  });
  if (!response.ok) {
    const problem = (await response.json()) as {
      code: string;
      detail: string;
      hint: string;
    };
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as T;
}

const hook = `/v1/webhooks/${encodeURIComponent(webhook)}`;

// 1. A signed webhook.test event, sent at once. It is tried once, never retried.
let message = await call<WebhookMessage>("POST", `${hook}/send_test`);
while (message.status === "pending") {
  await new Promise((resolve) => setTimeout(resolve, 1000));
  message = await call<WebhookMessage>("GET", `${hook}/messages/${message.id}`);
}
console.log(
  `Test ${message.id}: ${message.status} ${message.response_status ?? message.error ?? ""}`,
);

// 2. The failed messages, newest first. A replay keeps the webhook-id, so a receiver that stored it can skip a repeat.
const failed = await call<Page<WebhookMessage>>(
  "GET",
  `${hook}/messages?status=failed&limit=20`,
);
for (const old of failed.data) {
  const again = await call<WebhookMessage>(
    "POST",
    `${hook}/messages/${old.id}/replay`,
  );
  console.log(`Replaying ${again.id} (${again.event_type})`);
}

// 3. Or all failed messages made since a time, oldest first, in one call.
const since = new Date(Date.now() - 60 * 60 * 1000).toISOString();
const recovered = await call<{ replayed: number; skipped: number }>(
  "POST",
  `${hook}/recover`,
  { since },
);
console.log(
  `Recover sends ${recovered.replayed} again; ${recovered.skipped} wait for room in the queue.`,
);
