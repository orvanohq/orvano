import { OrvanoApiError } from "orvano";
import type { ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";
import { sleep } from "@/lib/sleep";

import type { ConfigAnswers, Entry } from "./config-export";

/** How many reads run at once, as `orvano pull` does. */
const parallelReads = 4;
/** A `429` is waited out when it asks for this long or less, at most this many times a request (the CLI's rule). */
const maxRetryAfterSeconds = 30;
const maxWaits = 3;

type Call = { project: ProjectId; signal: AbortSignal };
type List = (
  params: { limit: number; cursor?: string },
  call: Call,
) => Promise<{ data: readonly object[]; next_cursor: string | null }>;

/**
 * Reads every part of the project the export holds (spec 0098, *Reads*), from the server and never from the query
 * cache. The first failed read stops the others and is thrown: the caller never sees a part of the project.
 */
export async function readConfig(
  project: ProjectId,
  outer: AbortSignal,
): Promise<ConfigAnswers> {
  const failed = new AbortController();
  const call: Call = {
    project,
    signal: AbortSignal.any([outer, failed.signal]),
  };
  const gate = createGate(parallelReads);

  const one = <T>(request: () => Promise<T>): Promise<T> =>
    gate(async () => {
      for (let waits = 0; ; waits++) {
        call.signal.throwIfAborted();
        try {
          return await request();
        } catch (error) {
          const wait = waits < maxWaits ? retryAfter(error) : null;
          if (wait === null) {
            throw error;
          }
          await sleep(wait * 1_000, call.signal);
        }
      }
    });

  const all = async (list: List): Promise<Entry[]> => {
    const entries: object[] = [];
    let cursor: string | undefined;
    do {
      const page = await one(() => list({ limit: 100, cursor }, call));
      entries.push(...page.data);
      cursor = page.next_cursor ?? undefined;
    } while (cursor !== undefined);
    return entries as Entry[];
  };

  const templates = async () => {
    const summaries = await all((p, c) => management.emailTemplate.list(p, c));
    return Promise.all(
      summaries.map((summary) =>
        one(() => management.emailTemplate.get(String(summary["key"]), call)),
      ),
    ) as Promise<object[]> as Promise<Entry[]>;
  };
  const functions = async () => {
    const list = await all((p, c) => management.function.list(p, c));
    return Promise.all(
      list.map(async (fn) => {
        const triggers = await one(() =>
          management.functionTrigger.list(String(fn["name"]), call),
        );
        return { ...fn, triggers: triggers.data };
      }),
    );
  };

  try {
    const [
      signInMethods,
      security,
      oauthProviders,
      platforms,
      buckets,
      databases,
      rooms,
      topics,
      templateBodies,
      functionList,
      secrets,
      webhooks,
    ] = await Promise.all([
      one(() => management.signInMethods.get(call)),
      one(() => management.securitySettings.get(call)),
      all((p, c) => management.oauthProvider.list(p, c)),
      all((p, c) => management.platform.list(p, c)),
      all((p, c) => management.bucket.list(p, c)),
      all((p, c) => management.projectDatabase.list(p, c)),
      all((p, c) => management.roomRule.list(p, c)),
      all((p, c) => management.emailTopic.list(p, c)),
      templates(),
      functions(),
      all((p, c) => management.secret.list(p, c)),
      all((p, c) => management.webhook.list(p, c)),
    ]);
    return {
      signInMethods: signInMethods as object as Entry,
      security: security as object as Entry,
      oauthProviders,
      platforms,
      buckets,
      databases,
      rooms,
      topics,
      templates: templateBodies,
      functions: functionList,
      secrets,
      webhooks,
    };
  } catch (error) {
    failed.abort();
    throw error;
  }
}

/** How long a `429` asks to wait, or `null` when the error is another one or asks for too long. */
function retryAfter(error: unknown): number | null {
  return error instanceof OrvanoApiError &&
    error.status === 429 &&
    error.retryAfter !== null &&
    error.retryAfter <= maxRetryAfterSeconds
    ? error.retryAfter
    : null;
}

/** Runs at most `size` tasks at once, the others in the order they came. */
function createGate(size: number) {
  let running = 0;
  const waiting: (() => void)[] = [];
  return async <T>(task: () => Promise<T>): Promise<T> => {
    if (running >= size) {
      await new Promise<void>((resolve) => waiting.push(resolve));
    } else {
      running++;
    }
    try {
      return await task();
    } finally {
      const next = waiting.shift();
      if (next) {
        next();
      } else {
        running--;
      }
    }
  };
}
