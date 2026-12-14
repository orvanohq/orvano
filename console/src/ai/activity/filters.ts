import { z } from "zod";

import type { AgentActivityListParams, AgentTokenId } from "@orvano/management";

/**
 * The Activity tab's address grammar (spec 0080, AC-12): `agent` (an `agt_` ID), `via` (`mcp` or `api`, all when left
 * out) and `range` (`24h`, `30d`, `90d`; `7d` is the default and left out). A value the page cannot read is dropped and
 * named, never repaired.
 */
export const ranges = {
  "24h": 24 * 60 * 60_000,
  "7d": 7 * 24 * 60 * 60_000,
  "30d": 30 * 24 * 60 * 60_000,
  "90d": 90 * 24 * 60 * 60_000,
} as const;

export type ActivityRange = keyof typeof ranges;

export const rangeValues = Object.keys(ranges) as ActivityRange[];

export const rangeLabels: Record<ActivityRange, string> = {
  "24h": "Last 24 hours",
  "7d": "Last 7 days",
  "30d": "Last 30 days",
  "90d": "Last 90 days",
};

export const defaultRange: ActivityRange = "7d";

export type ActivityVia = "mcp" | "api";

export const viaLabels: Record<ActivityVia | "all", string> = {
  all: "MCP and API",
  mcp: "Through MCP",
  api: "Straight to the API",
};

const agentSchema = z
  .string()
  .regex(/^agt_[0-9a-hjkmnp-tv-z]{26}$/)
  .transform((value) => value as AgentTokenId);
const viaSchema = z.enum(["mcp", "api"]);
const rangeSchema = z.enum(["24h", "7d", "30d", "90d"]);

export type ActivityFilters = {
  agent: AgentTokenId | null;
  via: ActivityVia | null;
  range: ActivityRange;
};

export const defaultFilters: ActivityFilters = {
  agent: null,
  via: null,
  range: defaultRange,
};

/** The filters in the address, and the words for each value that was left out. */
export function readFilters(params: URLSearchParams): {
  filters: ActivityFilters;
  dropped: string[];
} {
  const filters: ActivityFilters = { ...defaultFilters };
  const dropped: string[] = [];
  const get = (key: string) => {
    const value = params.get(key);
    return value === null || value === "" ? null : value;
  };
  const agent = get("agent");
  if (agent !== null) {
    const parsed = agentSchema.safeParse(agent);
    if (parsed.success) {
      filters.agent = parsed.data;
    } else {
      dropped.push("an agent that is not an agt_ ID");
    }
  }
  const via = get("via");
  if (via !== null) {
    const parsed = viaSchema.safeParse(via);
    if (parsed.success) {
      filters.via = parsed.data;
    } else {
      dropped.push(`the via value "${via}"`);
    }
  }
  const range = get("range");
  if (range !== null) {
    const parsed = rangeSchema.safeParse(range);
    if (parsed.success) {
      filters.range = parsed.data;
    } else {
      dropped.push(`the time range "${range}"`);
    }
  }
  return { filters, dropped };
}

/** The address for these filters: the project first, then only what differs from the defaults. */
export function filtersQuery(
  project: string,
  filters: ActivityFilters,
): string {
  const params = new URLSearchParams({ project });
  if (filters.agent) {
    params.set("agent", filters.agent);
  }
  if (filters.via) {
    params.set("via", filters.via);
  }
  if (filters.range !== defaultRange) {
    params.set("range", filters.range);
  }
  return `?${params.toString()}`;
}

/** Whether any filter differs from the defaults. */
export function hasFilters(filters: ActivityFilters): boolean {
  return (
    filters.agent !== null ||
    filters.via !== null ||
    filters.range !== defaultRange
  );
}

/** The API's query for these filters, the range resolved against `now` (a time in milliseconds). */
export function listParams(
  filters: ActivityFilters,
  now: number,
): Omit<AgentActivityListParams, "cursor" | "limit"> {
  return {
    ...(filters.agent ? { agent_token_id: filters.agent } : {}),
    ...(filters.via ? { via: filters.via } : {}),
    occurred_from: new Date(now - ranges[filters.range])
      .toISOString()
      .replace(/\.\d{3}Z$/, "Z"),
  };
}
