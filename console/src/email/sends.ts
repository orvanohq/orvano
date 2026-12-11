"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import type {
  EmailSend,
  ProjectId,
  SendEmailRequest,
  User,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** Every cached read of a project's sends starts with this key. */
export function sendsKey(project: string) {
  return ["email-sends", project] as const;
}

/** `GET /v1/email/sends` (spec 0054, AC-17): the project's sends, newest first, 25 at a time. */
export function useSendsQuery(project: string) {
  return useInfiniteQuery({
    queryKey: [...sendsKey(project), "pages"],
    queryFn: ({ pageParam, signal }) =>
      management.emailSend.list(
        { limit: 25, ...(pageParam ? { cursor: pageParam } : {}) },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/**
 * `GET /v1/email/sends/{send_id}` (AC-17): one send and its counts, read again every 3 seconds until it is `done`, so
 * the Send tab shows it go from queued to sent.
 */
export function useSendQuery(project: string, send: EmailSend) {
  return useQuery({
    queryKey: [...sendsKey(project), "one", send.id],
    queryFn: ({ signal }) =>
      management.emailSend.get(send.id, {
        signal,
        project: project as ProjectId,
      }),
    initialData: send,
    initialDataUpdatedAt: 0,
    refetchInterval: (query) =>
      query.state.data?.status === "done" ? false : 3000,
    retry: false,
  });
}

/** `POST /v1/email/sends` (AC-10): one message to the users or the topic, fanned out in the background. */
export function createSend(project: string, body: SendEmailRequest) {
  return management.emailSend.create(body, { project: project as ProjectId });
}

/** `GET /v1/auth/users?search=` (spec 0027): the first 20 users whose email holds the text, for the user picker. */
export function useUserSearchQuery(project: string, search: string) {
  return useQuery({
    queryKey: ["auth-users", project, "email-picker", search],
    queryFn: ({ signal }) =>
      management.authUser.list(
        { limit: 20, ...(search ? { search } : {}) },
        { signal, project: project as ProjectId },
      ),
    enabled: search.length > 0,
    retry: false,
    staleTime: 10_000,
  });
}

/** The most users one send may name (AC-10). */
export const maxRecipients = 500;

/** A user chosen in the picker: its ID and the email shown for it. */
export type ChosenUser = Pick<User, "id" | "email">;

/** The variables of a send (AC-11): every send, then a topic send's extra two. */
export const userVariables = ["app_name", "email"] as const;
export const topicVariables = [
  ...userVariables,
  "topic_name",
  "unsubscribe_url",
] as const;

/** What each variable becomes, for the list under the fields. */
export const variableHelp: Record<string, string> = {
  app_name: "The project's name",
  email: "The recipient's email address",
  topic_name: "The topic's name",
  unsubscribe_url: "The recipient's own unsubscribe link",
};

const placeholder = /\{\{ *([a-z_]+) *\}\}/g;

/**
 * The first variable in `text` that this kind of send does not have (AC-11), or `null`. The server checks the same
 * and answers on the field; checking here saves a round trip.
 */
export function unknownVariable(
  text: string,
  allowed: readonly string[],
): string | null {
  for (const match of text.matchAll(placeholder)) {
    if (!allowed.includes(match[1])) {
      return match[1];
    }
  }
  return null;
}

/** The sample unsubscribe link of the preview (a topic send's real one holds a token per recipient). */
export const sampleUnsubscribeUrl =
  "https://example.com/console/unsubscribe/#token=sample";

/** A send's status in words (AC-17). */
export const sendStatusLabels: Record<string, string> = {
  queued: "Queued",
  sending: "Sending",
  done: "Done",
};

/** "1 user", "3 users". */
export function usersText(count: number): string {
  return `${count.toLocaleString("en-US")} ${count === 1 ? "user" : "users"}`;
}

const timeFormat = new Intl.DateTimeFormat("en-US", {
  month: "short",
  day: "numeric",
  hour: "numeric",
  minute: "2-digit",
});

/** A time in the browser's zone to the minute: "Dec 6, 9:41 AM". */
export function formatTime(iso: string): string {
  return timeFormat.format(new Date(iso));
}
