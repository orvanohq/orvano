import type { FunctionId, LogListParams, RequestId } from "@orvano/management";

import { logLevels } from "./follow";

/**
 * The services the Service filter offers, in order (spec 0071, AC-2). A later service (sites) joins by one entry here
 * and one label below, once the server writes it.
 */
export const logServices = [
  "api",
  "functions",
  "logs",
] as const satisfies readonly NonNullable<LogListParams["service"]>[];

export type LogService = (typeof logServices)[number];

/** A service in words; an entry of a service the console does not know shows its own name. */
export const serviceLabels: Record<string, string> = {
  api: "API",
  functions: "Functions",
  logs: "Log notices",
};

/** The relative ranges the Time filter offers, and their length in milliseconds. */
export const ranges = {
  "15m": 15 * 60_000,
  "1h": 60 * 60_000,
  "6h": 6 * 60 * 60_000,
  "24h": 24 * 60 * 60_000,
} as const;

export type Preset = keyof typeof ranges;
export type Range = Preset | "custom";

export const rangeLabels: Record<Range, string> = {
  "15m": "Last 15 minutes",
  "1h": "Last hour",
  "6h": "Last 6 hours",
  "24h": "Last 24 hours",
  custom: "Custom",
};

export const rangeValues: readonly Range[] = [
  "15m",
  "1h",
  "6h",
  "24h",
  "custom",
];

export type Order = "desc" | "asc";

export const orderLabels: Record<Order, string> = {
  desc: "Newest first",
  asc: "Oldest first",
};

/** The longest search text the API takes. */
export const maxSearch = 200;

const suffix = "[0-9a-hjkmnp-tv-z]{26}";

/** A `req_` ID, checked before any call. */
export const requestIdPattern = new RegExp(`^req_${suffix}$`);

/** A `fnc_` ID, checked before any call. */
export const functionIdPattern = new RegExp(`^fnc_${suffix}$`);

/** A UTC time as the address keeps it. */
const utcPattern = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,6})?)?Z$/;

/** Every filter of the page, as read from the address (AC-3). */
export type LogFilters = {
  range: Range;
  /** UTC RFC 3339, only with `range` `custom`. */
  since: string | null;
  until: string | null;
  service: LogService | null;
  level: (typeof logLevels)[number] | null;
  function: FunctionId | null;
  request_id: RequestId | null;
  q: string | null;
  order: Order;
  live: boolean;
};

export const defaultFilters: LogFilters = {
  range: "1h",
  since: null,
  until: null,
  service: null,
  level: null,
  function: null,
  request_id: null,
  q: null,
  order: "desc",
  live: false,
};

/** The address keys of the page, in the order it writes them. */
const keys = [
  "range",
  "since",
  "until",
  "service",
  "level",
  "function",
  "request_id",
  "q",
  "order",
  "live",
] as const;

function isUtc(value: string): boolean {
  return utcPattern.test(value) && !Number.isNaN(Date.parse(value));
}

/**
 * Reads the filters from the page address (AC-3). A value the page cannot read is left out and named in `dropped`,
 * never repaired; the default applies in its place.
 */
export function readFilters(params: URLSearchParams): {
  filters: LogFilters;
  dropped: string[];
} {
  const filters: LogFilters = { ...defaultFilters };
  const dropped: string[] = [];
  const get = (key: string) => {
    const value = params.get(key);
    return value === null || value === "" ? null : value;
  };

  const range = get("range");
  if (range !== null) {
    const known = rangeValues.find((r) => r === range);
    if (known) {
      filters.range = known;
    } else {
      dropped.push(`the time range "${range}"`);
    }
  }
  const since = get("since");
  const until = get("until");
  if (filters.range === "custom") {
    if (since && until && isUtc(since) && isUtc(until)) {
      filters.since = since;
      filters.until = until;
    } else {
      filters.range = defaultFilters.range;
      dropped.push("a custom range without two readable times");
    }
  } else if (since || until) {
    dropped.push("a start or end time without a custom range");
  }

  const service = get("service");
  if (service !== null) {
    const known = logServices.find((s) => s === service);
    if (known) {
      filters.service = known;
    } else {
      dropped.push(`the service "${service}"`);
    }
  }
  const level = get("level");
  if (level !== null) {
    const known = logLevels.find((l) => l === level);
    if (known) {
      filters.level = known;
    } else {
      dropped.push(`the level "${level}"`);
    }
  }
  const fn = get("function");
  if (fn !== null) {
    if (functionIdPattern.test(fn)) {
      filters.function = fn as FunctionId;
    } else {
      dropped.push("a function that is not a function ID (fnc_…)");
    }
  }
  const request = get("request_id");
  if (request !== null) {
    if (requestIdPattern.test(request)) {
      filters.request_id = request as RequestId;
    } else {
      dropped.push("a request ID that is not one (req_…)");
    }
  }
  const q = get("q");
  if (q !== null) {
    if (q.length <= maxSearch) {
      filters.q = q;
    } else {
      dropped.push(`a search over ${maxSearch} characters`);
    }
  }
  const order = get("order");
  if (order !== null) {
    if (order === "asc" || order === "desc") {
      filters.order = order;
    } else {
      dropped.push(`the order "${order}"`);
    }
  }
  const live = get("live");
  if (live !== null) {
    if (live === "1") {
      filters.live = true;
    } else {
      dropped.push(`the mode "${live}"`);
    }
  }
  return { filters, dropped };
}

/** The page address for these filters: only what differs from the defaults (AC-3). */
export function filtersQuery(project: string, filters: LogFilters): string {
  const params = new URLSearchParams({ project });
  const values: Record<(typeof keys)[number], string | null> = {
    range: filters.range === defaultFilters.range ? null : filters.range,
    since: filters.range === "custom" ? filters.since : null,
    until: filters.range === "custom" ? filters.until : null,
    service: filters.service,
    level: filters.level,
    function: filters.function,
    request_id: filters.request_id,
    q: filters.q,
    order: filters.order === "asc" ? "asc" : null,
    live: filters.live ? "1" : null,
  };
  for (const key of keys) {
    const value = values[key];
    if (value) {
      params.set(key, value);
    }
  }
  return params.toString();
}

/** Whether any filter but the mode differs from the defaults. */
export function hasFilters(filters: LogFilters): boolean {
  return (
    filters.range !== defaultFilters.range ||
    filters.service !== null ||
    filters.level !== null ||
    filters.function !== null ||
    filters.request_id !== null ||
    filters.q !== null ||
    filters.order !== defaultFilters.order
  );
}

/** Why a custom range runs no search, or null when it may (AC-3). */
export function customRangeProblem(filters: LogFilters): string | null {
  if (filters.range !== "custom" || !filters.since || !filters.until) {
    return null;
  }
  return Date.parse(filters.since) < Date.parse(filters.until)
    ? null
    : "The start must be before the end.";
}

/**
 * The parameters of one search (AC-4), without `limit` and `cursor`. A preset is resolved from `anchor`, the time the
 * search started, so every later page sends the same range; a request ID sends no range at all, so the server reads
 * its whole retention (spec 0065, AC-7).
 */
export function searchParams(
  filters: LogFilters,
  anchor: number,
): Omit<LogListParams, "limit" | "cursor"> {
  const params: Omit<LogListParams, "limit" | "cursor"> = {};
  if (!filters.request_id) {
    if (filters.range === "custom") {
      if (filters.since && filters.until) {
        params.since = filters.since;
        params.until = filters.until;
      }
    } else {
      params.since = new Date(anchor - ranges[filters.range]).toISOString();
      params.until = new Date(anchor).toISOString();
    }
  }
  if (filters.service) params.service = filters.service;
  if (filters.level) params.level = filters.level;
  if (filters.function) params.function = filters.function;
  if (filters.request_id) params.request_id = filters.request_id;
  if (filters.q) params.q = filters.q;
  if (filters.order === "asc") params.order = "asc";
  return params;
}

/** A UTC time as the value of a `datetime-local` field in the browser's zone ("2026-12-14T09:30"). */
export function toLocalInput(iso: string): string {
  const date = new Date(iso);
  const pad = (n: number) => String(n).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

/** A `datetime-local` value, read in the browser's zone, as UTC RFC 3339; null when it is not a time. */
export function fromLocalInput(value: string): string | null {
  if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2})?$/.test(value)) {
    return null;
  }
  const time = new Date(value).getTime();
  return Number.isNaN(time)
    ? null
    : new Date(time).toISOString().replace(/\.\d{3}Z$/, "Z");
}

/** The browser's time zone by name, for the note beside the custom range. */
export function browserZone(): string {
  return Intl.DateTimeFormat().resolvedOptions().timeZone;
}
