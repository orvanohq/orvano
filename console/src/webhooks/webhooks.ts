import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type {
  CreateWebhookRequest,
  ProjectId,
  UpdateWebhookRequest,
  Webhook,
  WebhookDelivery,
  WebhookId,
  WebhookMessage,
  WebhookMessageId,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** Every cached read of a project's webhooks starts with this key, so one change refreshes them all. */
export function webhooksKey(project: string) {
  return ["webhooks", project] as const;
}

/** `GET /v1/webhooks` (spec 0057, AC-1): newest first, 50 at a time, each with its last delivery. */
export function useWebhooksQuery(project: string) {
  return useInfiniteQuery({
    queryKey: [...webhooksKey(project), "pages"],
    queryFn: ({ pageParam, signal }) =>
      management.webhook.list(
        { limit: 50, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `GET /v1/webhooks/{webhook_id}`: one endpoint's query, for the deliveries view and the command palette. */
export function webhookQuery(project: string, webhook: string) {
  return {
    queryKey: [...webhooksKey(project), "one", webhook],
    queryFn: ({ signal }: { signal: AbortSignal }) =>
      management.webhook.get(webhook as WebhookId, {
        signal,
        project: project as ProjectId,
      }),
    retry: false,
  } as const;
}

/** `GET /v1/webhooks/{webhook_id}` (spec 0058, AC-18): the endpoint a deliveries view shows. */
export function useWebhookQuery(project: string, webhook: string) {
  return useQuery(webhookQuery(project, webhook));
}

/** The statuses a message can have, in the order the filter lists them (spec 0058, AC-9). */
export const messageStatuses = [
  "pending",
  "retrying",
  "succeeded",
  "failed",
  "canceled",
] as const;

/** Each message status in words, never by colour alone. */
export const messageStatusLabels: Record<string, string> = {
  pending: "Sending",
  retrying: "Waiting to retry",
  succeeded: "Succeeded",
  failed: "Failed",
  canceled: "Canceled",
};

/** Whether a message has ended: only an ended message can be replayed (AC-10). */
export function isFinal(message: Pick<WebhookMessage, "status">): boolean {
  return message.status !== "pending" && message.status !== "retrying";
}

/** `GET /v1/webhooks/{webhook_id}/messages` (AC-9): newest first, 50 at a time, optionally of one status. */
export function useMessagesQuery(
  project: string,
  webhook: string,
  status: string | null,
) {
  return useInfiniteQuery({
    queryKey: [...webhooksKey(project), "messages", webhook, status],
    queryFn: ({ pageParam, signal }) =>
      management.webhookMessage.list(
        webhook as WebhookId,
        {
          limit: 50,
          ...(status ? { status } : {}),
          ...(pageParam ? { cursor: pageParam } : {}),
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/**
 * `GET /v1/webhooks/{webhook_id}/messages/{message_id}` (AC-9): the body and every try. While the message is open the
 * panel follows it, every 2 seconds while it sends and every 15 while it waits to retry, until it ends (AC-18).
 */
export function useMessageQuery(
  project: string,
  webhook: string,
  message: string | null,
) {
  return useQuery({
    queryKey: [...webhooksKey(project), "message", webhook, message],
    queryFn: ({ signal }) =>
      management.webhookMessage.get(
        webhook as WebhookId,
        message as WebhookMessageId,
        { signal, project: project as ProjectId },
      ),
    enabled: message !== null,
    refetchInterval: (query) => {
      const status = query.state.data?.status;
      return status === "pending"
        ? 2000
        : status === "retrying"
          ? 15000
          : false;
    },
    retry: false,
  });
}

/** `POST /v1/webhooks/{webhook_id}/messages/{message_id}/replay` (AC-10): the same message, sent again now. */
export function replayMessage(
  project: string,
  webhook: string,
  message: string,
) {
  return management.webhookMessage.replay(
    webhook as WebhookId,
    message as WebhookMessageId,
    { project: project as ProjectId },
  );
}

/** `POST /v1/webhooks/{webhook_id}/recover` (AC-11): every failed message made since then, sent again. */
export function recoverWebhook(project: string, webhook: string, since: Date) {
  return management.webhook.recover(
    webhook as WebhookId,
    { since: since.toISOString() },
    { project: project as ProjectId },
  );
}

/** `POST /v1/webhooks/{webhook_id}/send_test` (AC-12): a signed `webhook.test` message. */
export function sendTestEvent(project: string, webhook: string) {
  return management.webhook.sendTest(webhook as WebhookId, {
    project: project as ProjectId,
  });
}

/** The recover picker's choices, in hours back from now; messages are kept 7 days. */
export const recoverChoices = [
  { value: "1", label: "The last hour" },
  { value: "6", label: "The last 6 hours" },
  { value: "24", label: "The last 24 hours" },
  { value: "72", label: "The last 3 days" },
  { value: "168", label: "The last 7 days" },
] as const;

/** A message's state in words: "Succeeded (200)", "Waiting to retry: Error status (500)", "Failed: Timed out". */
export function messageText(message: WebhookMessage): string {
  const status = messageStatusLabels[message.status] ?? message.status;
  const code = message.response_status ? ` (${message.response_status})` : "";
  const reason =
    message.error && message.status !== "succeeded"
      ? `: ${errorLabels[message.error] ?? message.error}`
      : "";
  return `${status}${reason}${code}`;
}

/** `GET /v1/webhooks/event_types` (AC-5): every type a webhook may receive, for the event picker. */
export function useEventTypesQuery(project: string) {
  return useQuery({
    queryKey: ["webhook-event-types", project],
    queryFn: ({ signal }) =>
      management.webhookEventType.list({
        signal,
        project: project as ProjectId,
      }),
    staleTime: Infinity,
    retry: false,
  });
}

/** `POST /v1/webhooks` (AC-2): answers the webhook with its secret, shown once. */
export function createWebhook(project: string, body: CreateWebhookRequest) {
  return management.webhook.create(body, { project: project as ProjectId });
}

/** `PATCH /v1/webhooks/{webhook_id}` (AC-4): only the fields sent change. */
export function updateWebhook(
  project: string,
  webhook: string,
  body: UpdateWebhookRequest,
) {
  return management.webhook.update(webhook as WebhookId, body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/webhooks/{webhook_id}` (AC-4): the endpoint and its messages. */
export function deleteWebhook(project: string, webhook: string) {
  return management.webhook.delete(webhook as WebhookId, {
    project: project as ProjectId,
  });
}

/** `POST /v1/webhooks/{webhook_id}/rotate_secret` (AC-17): a new secret; the old one signs too for the grace. */
export function rotateSecret(
  project: string,
  webhook: string,
  graceSeconds: number,
) {
  return management.webhook.rotateSecret(
    webhook as WebhookId,
    { grace_seconds: graceSeconds },
    { project: project as ProjectId },
  );
}

/** The grace choices of the rotate dialog, 24 hours first (the server's default). */
export const graceChoices = [
  { value: "86400", label: "24 hours" },
  { value: "3600", label: "1 hour" },
  { value: "604800", label: "7 days" },
  { value: "0", label: "None, stop the old secret now" },
] as const;

/** A delivery outcome code in words (AC-12). */
export const errorLabels: Record<string, string> = {
  address_not_allowed: "Address not allowed",
  dns_failed: "Name not found",
  connect_failed: "Could not connect",
  tls_failed: "TLS failed",
  timeout: "Timed out",
  redirect: "Redirected",
  http_status: "Error status",
  secret_unavailable: "Secret unavailable",
  endpoint_disabled: "Endpoint turned off",
  backlog: "Too many waiting",
  internal: "Did not finish",
};

/** The last delivery in words, never by colour alone: "Succeeded (200)", "Failed: Timed out", "None yet". */
export function deliveryText(delivery: WebhookDelivery | null): string {
  if (!delivery) {
    return "None yet";
  }
  const status = messageStatusLabels[delivery.status] ?? "Failed";
  const code = delivery.response_status ? ` (${delivery.response_status})` : "";
  const reason =
    delivery.error && delivery.status !== "succeeded"
      ? `: ${errorLabels[delivery.error] ?? delivery.error}`
      : "";
  return `${status}${code}${reason}`;
}

/** One pattern (AC-8): `*`, a type, a type prefix with `.*`, or a topic such as `db.default.posts.*`. */
export const patternShape = /^(\*|[a-z0-9_-]+(\.[a-z0-9_-]+){0,3}(\.\*)?)$/;

/** The patterns of the free field: one per line or comma, trimmed, no blanks, no repeats, in order. */
export function patternsOf(text: string): string[] {
  const seen = new Set<string>();
  for (const part of text.split(/[\n,]/)) {
    const pattern = part.trim();
    if (pattern !== "") {
      seen.add(pattern);
    }
  }
  return [...seen];
}

// The browser checks what helps you type; the server checks every rule again and its field errors land on the fields.
export const webhookSchema = z
  .object({
    url: z
      .string()
      .trim()
      .min(1, "Enter the URL Orvano posts to.")
      .max(2048, "A URL has at most 2,048 characters.")
      .refine((v) => {
        try {
          const url = new URL(v);
          return url.protocol === "https:" || url.protocol === "http:";
        } catch {
          return false;
        }
      }, "Enter a full URL, such as https://api.example.com/orvano."),
    events: z.array(z.string()),
    patterns: z.string(),
    description: z
      .string()
      .max(200, "A description has at most 200 characters."),
    enabled: z.boolean(),
  })
  .superRefine((values, context) => {
    const all = [...values.events, ...patternsOf(values.patterns)];
    if (all.length === 0) {
      context.addIssue({
        code: "custom",
        path: ["events"],
        message: "Pick at least one event, or enter a pattern.",
      });
    }
    const bad = patternsOf(values.patterns).find((p) => !patternShape.test(p));
    if (bad) {
      context.addIssue({
        code: "custom",
        path: ["patterns"],
        message: `${bad} is not a pattern. Use *, a type such as user.created, or a prefix such as db.default.posts.*.`,
      });
    }
  });

export type WebhookValues = z.infer<typeof webhookSchema>;

/** Splits a webhook's stored patterns into the picker's types and the free field's text. */
export function webhookValuesOf(
  webhook: Webhook | null,
  types: readonly string[],
): WebhookValues {
  if (!webhook) {
    return {
      url: "",
      events: [],
      patterns: "",
      description: "",
      enabled: true,
    };
  }
  return {
    url: webhook.url,
    ...splitEvents(webhook.events, types),
    description: webhook.description ?? "",
    enabled: webhook.enabled,
  };
}

/** Event patterns as the form holds them: the known types for the picker, the rest as the free field's lines. */
export function splitEvents(
  events: readonly string[],
  types: readonly string[],
): Pick<WebhookValues, "events" | "patterns"> {
  const known = new Set(types);
  return {
    events: events.filter((e) => known.has(e)),
    patterns: events.filter((e) => !known.has(e)).join("\n"),
  };
}

/** The patterns to send: the picked types in list order, then the free patterns, without repeats. */
export function eventsOf(values: WebhookValues): string[] {
  return [...new Set([...values.events, ...patternsOf(values.patterns)])];
}

/** The `PATCH` body: only the changed fields; an emptied description is `null`, which clears it. */
export function webhookPatchOf(
  values: WebhookValues,
  webhook: Webhook,
): UpdateWebhookRequest {
  const body: UpdateWebhookRequest = {};
  const url = values.url.trim();
  const description = values.description.trim();
  const events = eventsOf(values);
  if (url !== webhook.url) body.url = url;
  if (events.join("\n") !== webhook.events.join("\n")) body.events = events;
  if (description !== (webhook.description ?? "")) {
    body.description = description === "" ? null : description;
  }
  if (values.enabled !== webhook.enabled) body.enabled = values.enabled;
  return body;
}
