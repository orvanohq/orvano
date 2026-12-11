"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type {
  CreateTopicRequest,
  EmailTopic,
  ProjectId,
  UpdateTopicRequest,
  UserId,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** Every cached read of a project's topics starts with this key, so one change refreshes them all. */
export function topicsKey(project: string) {
  return ["email-topics", project] as const;
}

/** The cache key of one topic's subscribers. */
export function subscribersKey(project: string, topic: string) {
  return [...topicsKey(project), "subscribers", topic] as const;
}

/** `GET /v1/email/topics` (spec 0054, AC-2): the project's topics by key, 50 at a time, for the Topics table. */
export function useTopicsQuery(project: string) {
  return useInfiniteQuery({
    queryKey: [...topicsKey(project), "pages"],
    queryFn: ({ pageParam, signal }) =>
      management.emailTopic.list(
        { limit: 50, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/**
 * Every topic of the project, for the Send tab's select: walks every page (a project has at most
 * `Email:Topics:MaxPerProject` topics, 100 by default).
 */
export function useAllTopicsQuery(project: string) {
  return useQuery({
    queryKey: [...topicsKey(project), "all"],
    queryFn: async ({ signal }) => {
      const all: EmailTopic[] = [];
      for await (const topic of management.emailTopic.listAll(
        { limit: 100 },
        { signal, project: project as ProjectId },
      )) {
        all.push(topic);
      }
      return all;
    },
    retry: false,
  });
}

/** `GET /v1/email/topics/{topic}/subscribers` (AC-9): a topic's rows by user ID, 50 at a time, with their email. */
export function useSubscribersQuery(project: string, topic: string) {
  return useInfiniteQuery({
    queryKey: subscribersKey(project, topic),
    queryFn: ({ pageParam, signal }) =>
      management.emailTopic.listSubscribers(
        topic,
        { limit: 50, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `POST /v1/email/topics` (AC-1). */
export function createTopic(project: string, body: CreateTopicRequest) {
  return management.emailTopic.create(body, { project: project as ProjectId });
}

/** `PATCH /v1/email/topics/{topic}` (AC-2): the fields sent change; the key never does. */
export function updateTopic(
  project: string,
  topic: string,
  body: UpdateTopicRequest,
) {
  return management.emailTopic.update(topic, body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/email/topics/{topic}` (AC-2): the topic and every subscription row it had. */
export function deleteTopic(project: string, topic: string) {
  return management.emailTopic.delete(topic, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/email/topics/{topic}/subscribers/{user_id}` (AC-8): removes a subscribed row; an opt out stays. */
export function removeSubscriber(project: string, topic: string, user: string) {
  return management.emailTopic.removeSubscriber(topic, user as UserId, {
    project: project as ProjectId,
  });
}

/** A subscription's state in words. */
export const stateLabels: Record<string, string> = {
  subscribed: "Subscribed",
  opted_out: "Opted out",
};

/** Who made a subscription's last change, in words (AC-3). */
export const changedByLabels: Record<string, string> = {
  user: "The user, in the app",
  link: "The user, by unsubscribe link",
  server: "A server key",
  console: "A console member",
};

/** A topic key (AC-1): lowercase letters, digits, `_` and `-`, starting with a letter or digit, at most 63. */
export const topicKeyPattern = /^[a-z0-9][a-z0-9_-]{0,62}$/;

// Control characters other than the line breaks a description may hold.
const control = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/;
const anyControl = /[\u0000-\u001f\u007f]/;

// The browser checks what helps you type; the server checks every rule again and its field errors land on the fields.
export const topicSchema = z.object({
  key: z
    .string()
    .trim()
    .min(1, "Enter a key.")
    .refine(
      (v) => topicKeyPattern.test(v),
      "Use 1 to 63 lowercase letters, digits, _ or -, starting with a letter or digit, such as news.",
    ),
  name: z
    .string()
    .trim()
    .min(1, "Enter a name.")
    .max(100, "A name has at most 100 characters.")
    .refine((v) => !anyControl.test(v), "Remove the control characters."),
  description: z
    .string()
    .max(500, "A description has at most 500 characters.")
    .refine((v) => !control.test(v), "Remove the control characters."),
  selfService: z.boolean(),
});

export type TopicValues = z.infer<typeof topicSchema>;

/** The form's values for a topic, or the defaults for a new one (self service on). */
export function topicValuesOf(topic: EmailTopic | null): TopicValues {
  return topic
    ? {
        key: topic.key,
        name: topic.name,
        description: topic.description ?? "",
        selfService: topic.self_service,
      }
    : { key: "", name: "", description: "", selfService: true };
}

/** The `PATCH` body: only the changed fields; an emptied description is `null`, which clears it. */
export function topicPatchOf(
  values: TopicValues,
  topic: EmailTopic,
): UpdateTopicRequest {
  const body: UpdateTopicRequest = {};
  const name = values.name.trim();
  const description = values.description.trim();
  if (name !== topic.name) body.name = name;
  if (description !== (topic.description ?? "")) {
    body.description = description === "" ? null : description;
  }
  if (values.selfService !== topic.self_service) {
    body.self_service = values.selfService;
  }
  return body;
}

/** "12 subscribers", "1 subscriber". */
export function subscribersText(count: number): string {
  return `${count.toLocaleString("en-US")} ${count === 1 ? "subscriber" : "subscribers"}`;
}
