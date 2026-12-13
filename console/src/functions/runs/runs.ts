import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import type { RunId } from "@orvano/management";

import { management } from "@/lib/api/transport";

import { functionKey, inProject } from "../functions";

/** Every outcome a run can record (spec 0062 AC-11, spec 0064 AC-14), in the order the filter lists them. */
export const runOutcomes = [
  "ok",
  "timeout",
  "out_of_memory",
  "crashed",
  "start_failed",
  "response_too_large",
  "bad_answer",
  "busy",
  "unavailable",
  "failed",
  "canceled",
  "not_deployed",
  "secrets_unavailable",
  "depth_exceeded",
] as const;

/** Each outcome in words (spec 0068, AC-8). */
export const outcomeLabels: Record<string, string> = {
  ok: "Succeeded",
  timeout: "Timed out",
  out_of_memory: "Out of memory",
  crashed: "Crashed",
  start_failed: "Failed to start",
  response_too_large: "Answer too large",
  bad_answer: "Bad answer",
  busy: "Busy",
  unavailable: "Unavailable",
  failed: "Failed",
  canceled: "Canceled",
  not_deployed: "Not deployed",
  secrets_unavailable: "Secrets unavailable",
  depth_exceeded: "Too many nested calls",
};

/** An outcome in words, or the value itself for one this console does not know yet. */
export function outcomeText(outcome: string): string {
  return outcomeLabels[outcome] ?? outcome;
}

/** Each trigger in words. */
const triggerLabels: Record<string, string> = {
  http: "HTTP",
  call: "Direct call",
  event: "Event",
  cron: "Schedule",
};

/** A run's trigger in words. */
export function triggerText(trigger: string): string {
  return triggerLabels[trigger] ?? trigger;
}

const callerLabels: Record<string, string> = {
  guest: "Guest",
  user: "User",
  api_key: "API key",
  agent: "Agent",
  function: "Function",
  system: "Orvano",
};

/** A run's caller in words: the kind, then its ID when there is one (AC-8). */
export function callerText(type: string, id: string | null): string {
  const kind = callerLabels[type] ?? type;
  return id ? `${kind} ${id}` : kind;
}

/** Reads `?outcome=`: a known outcome, or nothing with the dropped value to name in a notice (AC-8). */
export function readOutcome(value: string | null): {
  outcome: string | null;
  dropped: string | null;
} {
  if (!value) {
    return { outcome: null, dropped: null };
  }
  return (runOutcomes as readonly string[]).includes(value)
    ? { outcome: value, dropped: null }
    : { outcome: null, dropped: value };
}

/** The runs query key of one function. */
export function runsKey(project: string, name: string) {
  return [...functionKey(project, name), "runs"] as const;
}

/** `function_run.list`, 50 a page, newest first, with the outcome filter (AC-8). */
export function useRunsQuery(
  project: string,
  name: string,
  outcome: string | null,
) {
  return useInfiniteQuery({
    queryKey: [...runsKey(project, name), outcome],
    queryFn: ({ pageParam, signal }) =>
      management.functionRun.list(
        name,
        { limit: 50, cursor: pageParam, outcome: outcome ?? undefined },
        inProject(project, signal),
      ),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.next_cursor ?? undefined,
    retry: false,
  });
}

/** `function_run.get` for the run sheet (AC-9). */
export function useRun(project: string, name: string, run: string | null) {
  return useQuery({
    queryKey: [...runsKey(project, name), "run", run],
    queryFn: ({ signal }) =>
      management.functionRun.get(
        name,
        (run ?? "") as RunId,
        inProject(project, signal),
      ),
    enabled: run !== null,
    retry: false,
  });
}
