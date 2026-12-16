import { useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type {
  CreateTriggerRequest,
  FunctionTrigger,
  TriggerId,
  UpdateTriggerRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";
import { patternShape, patternsOf } from "@/webhooks/webhooks";

import { functionKey, inProject } from "../functions";

/** The triggers query key of one function. */
export function triggersKey(project: string, name: string) {
  return [...functionKey(project, name), "triggers"] as const;
}

/** `function_trigger.list` (spec 0068, AC-13): at most 10, oldest first, not paged. */
export function useTriggersQuery(project: string, name: string) {
  return useQuery({
    queryKey: triggersKey(project, name),
    queryFn: ({ signal }) =>
      management.functionTrigger.list(name, inProject(project, signal)),
    retry: false,
  });
}

/** Every IANA time zone the browser knows, `UTC` first (AC-13). */
export function timeZones(): string[] {
  const all =
    typeof Intl.supportedValuesOf === "function"
      ? Intl.supportedValuesOf("timeZone")
      : [];
  return ["UTC", ...all.filter((zone) => zone !== "UTC")];
}

/** The most event patterns a trigger holds (spec 0064 AC-1). */
export const maxPatterns = 20;

export const triggerSchema = z
  .object({
    kind: z.enum(["event", "cron"]),
    events: z.array(z.string()),
    patterns: z.string(),
    cron: z.string(),
    time_zone: z.string(),
    description: z
      .string()
      .max(200, "A description has at most 200 characters."),
    enabled: z.boolean(),
  })
  .superRefine((values, context) => {
    if (values.kind === "event") {
      const all = eventsOf(values);
      if (all.length === 0) {
        context.addIssue({
          code: "custom",
          path: ["events"],
          message: "Pick at least one event, or enter a pattern.",
        });
      } else if (all.length > maxPatterns) {
        context.addIssue({
          code: "custom",
          path: ["events"],
          message: `A trigger has at most ${maxPatterns} patterns.`,
        });
      }
      const bad = patternsOf(values.patterns).find(
        (p) => !patternShape.test(p),
      );
      if (bad) {
        context.addIssue({
          code: "custom",
          path: ["patterns"],
          message: `${bad} is not a pattern. Use *, a type such as user.created, or a prefix such as db.default.posts.*.`,
        });
      }
    } else if (values.cron.trim() === "") {
      context.addIssue({
        code: "custom",
        path: ["cron"],
        message: "Enter a cron line, such as 0 9 * * * for every day at 9:00.",
      });
    }
  });

export type TriggerValues = z.infer<typeof triggerSchema>;

/** The patterns to send: the picked types in list order, then the free patterns, without repeats. */
export function eventsOf(
  values: Pick<TriggerValues, "events" | "patterns">,
): string[] {
  return [...new Set([...values.events, ...patternsOf(values.patterns)])];
}

/** A trigger's form values: its stored patterns split into the picker's types and the free field. */
export function triggerValuesOf(
  trigger: FunctionTrigger | null,
  types: readonly string[],
): TriggerValues {
  if (!trigger) {
    return {
      kind: "event",
      events: [],
      patterns: "",
      cron: "",
      time_zone: "UTC",
      description: "",
      enabled: true,
    };
  }
  const known = new Set(types);
  const events = trigger.events ?? [];
  return {
    kind: trigger.kind === "cron" ? "cron" : "event",
    events: events.filter((e) => known.has(e)),
    patterns: events.filter((e) => !known.has(e)).join("\n"),
    cron: trigger.cron ?? "",
    time_zone: trigger.time_zone ?? "UTC",
    description: trigger.description ?? "",
    enabled: trigger.enabled,
  };
}

/** The create body: only the chosen kind's fields. */
export function triggerCreateOf(values: TriggerValues): CreateTriggerRequest {
  const description = values.description.trim();
  return {
    kind: values.kind,
    ...(values.kind === "event"
      ? { events: eventsOf(values) }
      : { cron: values.cron.trim(), time_zone: values.time_zone }),
    ...(description !== "" ? { description } : {}),
    enabled: values.enabled,
  };
}

/** The `PATCH` body: only changed fields, never `kind` (spec 0064 AC-2); an emptied description is `null`. */
export function triggerPatchOf(
  values: TriggerValues,
  trigger: FunctionTrigger,
): UpdateTriggerRequest {
  const body: UpdateTriggerRequest = {};
  if (trigger.kind === "event") {
    const events = eventsOf(values);
    const before = trigger.events ?? [];
    if (
      events.length !== before.length ||
      events.some((e, i) => e !== before[i])
    ) {
      body.events = events;
    }
  } else {
    if (values.cron.trim() !== (trigger.cron ?? "")) {
      body.cron = values.cron.trim();
    }
    if (values.time_zone !== (trigger.time_zone ?? "UTC")) {
      body.time_zone = values.time_zone;
    }
  }
  const description = values.description.trim();
  if (description !== (trigger.description ?? "")) {
    body.description = description === "" ? null : description;
  }
  if (values.enabled !== trigger.enabled) {
    body.enabled = values.enabled;
  }
  return body;
}

export function createTrigger(
  project: string,
  name: string,
  body: CreateTriggerRequest,
) {
  return management.functionTrigger.create(name, body, inProject(project));
}

export function updateTrigger(
  project: string,
  name: string,
  trigger: TriggerId,
  body: UpdateTriggerRequest,
) {
  return management.functionTrigger.update(
    name,
    trigger,
    body,
    inProject(project),
  );
}

export function deleteTrigger(
  project: string,
  name: string,
  trigger: TriggerId,
) {
  return management.functionTrigger.delete(name, trigger, inProject(project));
}
