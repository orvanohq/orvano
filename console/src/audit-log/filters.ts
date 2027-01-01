import { z } from "zod";

/** The actor types, in the order the filter offers them (spec 0014, "Console"). */
export const actorTypes = [
  "account",
  "api_key",
  "agent",
  "function",
  "user",
  "system",
  "anonymous",
] as const;

export type AuditActorType = (typeof actorTypes)[number];

/** The relative time ranges the Time filter offers, and their length in milliseconds. */
export const ranges = {
  "24h": 24 * 60 * 60 * 1000,
  "7d": 7 * 24 * 60 * 60 * 1000,
  "30d": 30 * 24 * 60 * 60 * 1000,
} as const;

export type Range = keyof typeof ranges;

/**
 * Every filter as it sits in the page address: the API's parameter names, plus `range` for a relative time. A value
 * is kept as typed, even when it is bad, so the page can show the message beside its field.
 */
export type AuditFilters = {
  project_id?: string;
  actor_type?: string;
  actor_id?: string;
  action?: string;
  target_type?: string;
  target_id?: string;
  request_id?: string;
  range?: string;
  occurred_from?: string;
  occurred_until?: string;
};

export type FilterField = keyof AuditFilters;

export const filterFields: readonly FilterField[] = [
  "project_id",
  "actor_type",
  "actor_id",
  "action",
  "target_type",
  "target_id",
  "request_id",
  "range",
  "occurred_from",
  "occurred_until",
];

/** The fields under "More filters". */
export const moreFields: readonly FilterField[] = [
  "actor_id",
  "target_type",
  "target_id",
  "request_id",
];

const suffix = "[0-9a-hjkmnp-tv-z]{26}";

/** A valid `aud_` ID: checked before any call for the sheet's `?event=`. */
export const eventIdPattern = new RegExp(`^aud_${suffix}$`);

/** The kind of actor each ID prefix names. */
const actorPrefixes: Record<string, AuditActorType> = {
  acc: "account",
  usr: "user",
  key: "api_key",
  agt: "agent",
  fnc: "function",
};

// The grammars of spec 0014's filter table, so a bad value shows before any call.
const rules: Record<FilterField, z.ZodType<string>> = {
  project_id: z
    .string()
    .regex(new RegExp(`^prj_${suffix}$`), "Use a project ID (prj_…)."),
  actor_type: z.enum(actorTypes, { error: "Pick an actor type." }),
  actor_id: z
    .string()
    .regex(
      new RegExp(`^(acc|usr|key|agt|fnc)_${suffix}$`),
      "Use an account, user, API key, agent or function ID (acc_, usr_, key_, agt_ or fnc_).",
    ),
  action: z
    .string()
    .regex(
      /^([a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,2}|[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)?\.\*)$/,
      "Use one action, such as api_key.created, or a family such as api_key.*.",
    ),
  target_type: z
    .string()
    .regex(
      /^[a-z][a-z0-9_]{0,62}$/,
      "Use lowercase letters, digits and underscores, such as api_key.",
    ),
  target_id: z
    .string()
    .min(1, "Enter a target ID.")
    .max(255, "Use at most 255 characters."),
  request_id: z
    .string()
    .regex(new RegExp(`^req_${suffix}$`), "Use a request ID (req_…)."),
  range: z.enum(["24h", "7d", "30d"], { error: "Pick a time range." }),
  occurred_from: z
    .string()
    .regex(
      /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,6})?Z$/,
      "Enter a date and time.",
    ),
  occurred_until: z
    .string()
    .regex(
      /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,6})?Z$/,
      "Enter a date and time.",
    ),
};

/** The filters in an address, each value as it was typed, and a message for every bad one. */
export type ParsedFilters = {
  filters: AuditFilters;
  errors: Partial<Record<FilterField, string>>;
};

/** Reads the filters from the page address and checks each one (spec 0014, AC-17). */
export function parseFilters(params: URLSearchParams): ParsedFilters {
  const filters: AuditFilters = {};
  const errors: Partial<Record<FilterField, string>> = {};
  for (const field of filterFields) {
    const value = params.get(field);
    if (value === null || value === "") {
      continue;
    }
    filters[field] = value;
    const result = rules[field].safeParse(value);
    if (!result.success) {
      errors[field] = result.error.issues[0]?.message ?? "Check this value.";
    }
  }

  if (filters.target_id && !filters.target_type && !errors.target_type) {
    errors.target_type = "Enter a target type to filter by a target ID.";
  }

  if (filters.actor_id && !errors.actor_id && filters.actor_type) {
    const kind = actorPrefixes[filters.actor_id.slice(0, 3)];
    if (!errors.actor_type && kind !== filters.actor_type) {
      errors.actor_id = "This ID belongs to another kind of actor.";
    }
  }

  if (filters.range && (filters.occurred_from || filters.occurred_until)) {
    errors.range = "Use a range or custom times, not both.";
  }

  if (
    filters.occurred_from &&
    filters.occurred_until &&
    !errors.occurred_from &&
    !errors.occurred_until &&
    Date.parse(filters.occurred_until) <= Date.parse(filters.occurred_from)
  ) {
    errors.occurred_until = "Pick a time after From.";
  }

  return { filters, errors };
}

/** Whether any filter is set. */
export function hasFilters(filters: AuditFilters): boolean {
  return filterFields.some((field) => filters[field] !== undefined);
}

/** The page address's query string for these filters, and the open event when one is open. */
export function addressOf(
  filters: AuditFilters,
  event?: string | null,
): string {
  const params = new URLSearchParams();
  for (const field of filterFields) {
    const value = filters[field];
    if (value !== undefined && value !== "") {
      params.set(field, value);
    }
  }
  if (event) {
    params.set("event", event);
  }
  const query = params.toString();
  return query ? `?${query}` : "";
}

/**
 * The list call's query string. A relative range becomes a fixed `occurred_from`, counted back from `resolvedAt`
 * (the time the filter was applied or Refresh pressed), so every page of one list sends the same query.
 */
export function apiQueryOf(filters: AuditFilters, resolvedAt: number): string {
  const params = new URLSearchParams();
  for (const field of filterFields) {
    const value = filters[field];
    if (value === undefined || field === "range") {
      continue;
    }
    params.set(field, value);
  }
  const range = filters.range as Range | undefined;
  if (range && range in ranges) {
    params.set(
      "occurred_from",
      new Date(resolvedAt - ranges[range]).toISOString(),
    );
  }
  return params.toString();
}

/** A UTC time from the address as the value of a `datetime-local` field, in the browser's time zone. */
export function toLocalInput(iso: string | undefined): string {
  if (!iso || Number.isNaN(Date.parse(iso))) {
    return "";
  }
  const date = new Date(iso);
  const pad = (n: number) => String(n).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`;
}

/** A `datetime-local` value (local time) as UTC with `Z`, the only form the address and the API get. */
export function fromLocalInput(value: string): string | undefined {
  if (!value) {
    return undefined;
  }
  const time = new Date(value).getTime();
  return Number.isNaN(time) ? value : new Date(time).toISOString();
}

/** The actor type an actor ID's prefix names, if any. */
export function actorTypeOfId(id: string): AuditActorType | undefined {
  return actorPrefixes[id.slice(0, 3)];
}
